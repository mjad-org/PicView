using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PicView.Avalonia.MotionPhoto;
using PicView.Core.DebugTools;
using PicView.Core.ImageDecoding;
using PicView.Core.Models;
using PicView.Core.MotionPhoto;
using PicView.Core.Sizing;
using PicView.Core.ViewModels;
using R3;

namespace PicView.Avalonia.Views.UC;

/// <summary>
/// Overlay that plays the embedded video of a motion photo on top of the still cover image.
/// Behavior: show the cover with a badge, play the video once when triggered, then freeze
/// back onto the cover (the badge remains so it can be replayed). Any failure degrades to
/// showing only the still image.
/// <para>
/// Video frames are produced as BGRA32 buffers by <see cref="MotionPhotoDecoder"/>
/// (a statically-linked, purpose-built FFmpeg) and rendered by
/// <see cref="MotionPhotoVideoSurface"/>, which works on every display stack including
/// Wayland and lets the video follow the normal Avalonia compositor. Playback is
/// video-only by design; motion photos never produce sound.
/// </para>
/// </summary>
public partial class MotionPhotoView : UserControl, IDisposable
{
    /// <summary>Inset between the badge and the corner of the image it is anchored to.</summary>
    private const double BadgeCornerInset = 15;

    /// <summary>
    /// Vertical offset of the badge below its anchor. When the interface is hidden,
    /// the alternative title bar with the window controls overlays the top of the view,
    /// so the badge is moved below it; with multiple tabs the tab bar shifts that bar
    /// down by the tab height.
    /// </summary>
    private const double BadgeTopInsetBelowAltBar = 45;

    private const double BadgeTopInsetBelowAltBarMultiTab = 45 + SizeDefaults.TabHeight;

    private Stream? _videoStream;
    private MotionPhotoDecoder? _decoder;
    private ImageModel? _model;
    private IDisposable? _uiShownSubscription;
    private TranslateTransform? _badgeOffset;
    private double _badgeTopInset = BadgeCornerInset;
    private bool _isSessionBusy;
    private bool _firstFrameShownInSession;
    private bool _isDisposed;
    private double _playbackSpeed = 1.0;
    private bool _isLoopEnabled;

    /// <summary>Raised on the UI thread when video playback starts (zoom/pan should be locked).</summary>
    public event EventHandler? PlaybackStarted;

    /// <summary>Raised on the UI thread when video playback stops (zoom/pan can be unlocked).</summary>
    public event EventHandler? PlaybackStopped;

    /// <summary>
    /// Raised on the UI thread when playback switches between playing and paused, so a
    /// transport bar can update its play/pause button.
    /// </summary>
    public event EventHandler? PlaybackStateChanged;

    /// <summary>
    /// Raised on the UI thread when playback was requested but cannot start, because the
    /// embedded video could not be read or no decoder is available. The badge stays visible:
    /// the file <em>is</em> a motion photo, and taking the affordance away made a failed
    /// start look like the photo reacting and then doing nothing.
    /// </summary>
    public event EventHandler? PlaybackUnavailable;

    /// <summary>
    /// Raised on the UI thread when the first video frame is shown for a playback
    /// session, so the underlying still image can be hidden while the video covers it.
    /// </summary>
    public event EventHandler? FirstFrameShown;

    /// <summary>Whether video is currently playing or paused.</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>Whether playback is currently frozen on a frame by the user.</summary>
    public bool IsPaused => _decoder?.IsPaused ?? false;

    /// <summary>Length of the current clip in seconds, or 0 when it is not playing or unknown.</summary>
    public double Duration => _decoder?.Duration ?? 0;

    /// <summary>Position of the currently shown frame in seconds from the start of the clip.</summary>
    public double Position => _decoder?.Position ?? 0;

    /// <summary>
    /// Playback rate for the current and following clips. Motion photo clips carry no
    /// audio, so changing the rate only changes how fast the frames go by.
    /// </summary>
    public double PlaybackSpeed
    {
        get => _playbackSpeed;
        set
        {
            _playbackSpeed = MotionPhotoPlaybackClock.Clamp(value);
            if (_decoder is not null)
            {
                _decoder.PlaybackSpeed = _playbackSpeed;
            }
        }
    }

    /// <summary>Whether playback restarts when the clip ends instead of returning to the cover.</summary>
    public bool IsLoopEnabled
    {
        get => _isLoopEnabled;
        set
        {
            _isLoopEnabled = value;
            if (_decoder is not null)
            {
                _decoder.Loop = value;
            }
        }
    }

    /// <summary>
    /// Jumps playback to <paramref name="seconds"/> from the start of the clip. Starting a
    /// playback session at that position when nothing is playing yet means a seek from the
    /// cover image works the same as a seek during playback.
    /// </summary>
    public void SeekTo(double seconds)
    {
        if (_decoder is not null)
        {
            _decoder.SeekTo(seconds);
            return;
        }

        if (!IsVisible || _isSessionBusy)
        {
            return;
        }

        _ = PlayAsync(seconds);
    }

    /// <summary>Whether the current image is a playable motion photo (badge or video is shown).</summary>
    public bool IsMotionPhotoActive => IsVisible;

    /// <summary>
    /// Whether the auto-play setting may trigger playback for this view. Disabled for the
    /// secondary (side-by-side) view so two clips never start on their own at once.
    /// </summary>
    public bool AllowAutoPlay { get; set; } = true;

    public MotionPhotoView()
    {
        InitializeComponent();
        PlayBadge.Click += OnPlayBadgeClicked;
    }

    /// <summary>
    /// Re-hosts the play badge into a floating overlay panel outside the transformed
    /// image container, so it stays upright when the image is rotated, flipped or
    /// zoomed while the hosting view keeps it anchored to the image's on-screen
    /// top-right corner. The video surface stays behind to cover the image.
    /// Must be called once by the hosting view before the badge can be shown.
    /// </summary>
    public void FloatBadge(Panel overlayHost)
    {
        if (ReferenceEquals(PlayBadge.Parent, overlayHost))
        {
            return;
        }

        (PlayBadge.Parent as Panel)?.Children.Remove(PlayBadge);
        overlayHost.Children.Add(PlayBadge);

        // The badge is placed top-left in the overlay and translated to its anchor,
        // which the hosting view recomputes via UpdateBadgePosition()
        _badgeOffset = new TranslateTransform();
        PlayBadge.RenderTransform = _badgeOffset;
    }

    /// <summary>
    /// Anchors the floating badge to the given point, which is the on-screen top-right
    /// corner of this view expressed in the overlay host's coordinate space. The badge
    /// is clamped inside the host bounds, so it rests against the panel edges when the
    /// corner is zoomed or panned out of view. A null corner leaves the previous position.
    /// </summary>
    internal void UpdateBadgePosition(Point? visualTopRightCorner, Size hostSize)
    {
        if (_badgeOffset is null || visualTopRightCorner is not { } corner)
        {
            return;
        }

        var badgeBounds = PlayBadge.Bounds;
        var left = corner.X - badgeBounds.Width - BadgeCornerInset;
        var top = corner.Y + _badgeTopInset;

        // Clamped positions keep the same inset from the panel edges as from the
        // image corner, so the badge rests 15px inside the panel rather than on it
        _badgeOffset.X = Math.Clamp(left, BadgeCornerInset,
            Math.Max(BadgeCornerInset, hostSize.Width - badgeBounds.Width - BadgeCornerInset));
        _badgeOffset.Y = Math.Clamp(top, _badgeTopInset,
            Math.Max(_badgeTopInset, hostSize.Height - badgeBounds.Height - BadgeCornerInset));
    }

    /// <summary>
    /// Called whenever a new image is displayed. Stops any running playback and prepares
    /// (or hides) the motion photo overlay for the new model. Null hides the overlay.
    /// </summary>
    public void OnImageChanged(ImageModel? model)
    {
        Stop();
        _model = model;
        EnsureUiStateSubscription();
        UpdateBadgeInset();

        if (model is { ImageType: ImageType.MotionPhoto, MotionPhoto: not null }  && FFmpegService.TryInitialize())
        {
            IsVisible = true;
            PlayBadge.IsVisible = true;
            if (AllowAutoPlay && Settings.UIProperties.AutoPlayMotionPhotos)
            {
                _ = PlayAsync();
            }
        }
        else
        {
            // The badge no longer hides with the view, so it must be hidden explicitly
            IsVisible = false;
            PlayBadge.IsVisible = false;
        }
    }

    /// <summary>
    /// When the interface is hidden (fullscreen), the alternative title bar with the
    /// window controls overlays the top of the view and takes pointer input there, so
    /// the badge is moved below it. With multiple tabs the tab bar shifts that bar
    /// down by the tab height.
    /// </summary>
    private void UpdateBadgeInset()
    {
        if (DataContext is not TabViewModel tab || tab.ParentWindowContext.IsUIShown.Value)
        {
            _badgeTopInset = BadgeCornerInset;
            return;
        }

        _badgeTopInset = tab.ParentWindowContext.WindowTabs.Tabs.CurrentValue.Count >= 2
            ? BadgeTopInsetBelowAltBarMultiTab
            : BadgeTopInsetBelowAltBar;
    }

    private void EnsureUiStateSubscription()
    {
        if (_uiShownSubscription is not null || DataContext is not TabViewModel tab)
        {
            return;
        }

        _uiShownSubscription = tab.ParentWindowContext.IsUIShown.AsObservable().Subscribe(_ => UpdateBadgeInset());
    }

    /// <summary>
    /// Toggles between play and pause when playback is running, otherwise starts playback.
    /// Used by the Space keyboard shortcut.
    /// </summary>
    public void TogglePlayPause()
    {
        if (_decoder is not null && IsPlaying)
        {
            if (_decoder.IsPaused)
            {
                _decoder.Resume();
            }
            else
            {
                _decoder.Pause();
            }

            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (IsVisible && !IsPlaying)
        {
            _ = PlayAsync();
        }
    }

    /// <summary>
    /// Stops playback and returns to the cover image. Returns true when playback was active.
    /// Used by the Escape keyboard shortcut.
    /// </summary>
    public bool StopIfPlaying()
    {
        if (!IsPlaying)
        {
            return false;
        }

        Stop();
        PlayBadge.IsVisible = true;
        return true;
    }

    /// <summary>
    /// Starts motion photo playback: extracts the video on demand, decodes it with the
    /// bundled FFmpeg and presents the frames once. Pass <paramref name="startSeconds"/>
    /// to begin at a specific position instead of at the start of the clip.
    /// </summary>
    public async Task PlayAsync(double startSeconds = 0)
    {
        if (_isSessionBusy || IsPlaying || _isDisposed)
        {
            return;
        }

        var model = _model;
        if (model?.ImageType is not ImageType.MotionPhoto || model.MotionPhoto is null || model.FileInfo is null)
        {
            return;
        }

        if (!FFmpegService.TryInitialize())
        {
            ReportPlaybackUnavailable();
            return;
        }

        _isSessionBusy = true;
        var cancellationToken = (DataContext as TabViewModel)?.GetTabCancellation().Token ?? CancellationToken.None;
        Stream? stream = null;
        try
        {
            stream = await MotionPhotoExtractor.ExtractAsync(
                model.FileInfo, model.MotionPhoto, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoView), nameof(PlayAsync), e);
        }

        if (stream is null)
        {
            _isSessionBusy = false;
            // Nothing playable in this file; stay on the still image but keep the badge,
            // so a retry is possible and the photo does not appear to swallow the click
            ReportPlaybackUnavailable();
            return;
        }

        try
        {
            _videoStream = stream;
            _decoder = MotionPhotoDecoder.Create(stream);
            if (_decoder is null)
            {
                // The bytes are there but no video could be opened from them (unsupported
                // codec, or a vendor layout the demuxer rejects)
                CleanupSession();
                _isSessionBusy = false;
                ReportPlaybackUnavailable();
                return;
            }

            _firstFrameShownInSession = false;
            _decoder.Loop = _isLoopEnabled;
            _decoder.PlaybackSpeed = _playbackSpeed;
            _decoder.FrameReady += OnFrameReady;
            _decoder.Ended += OnPlaybackEnded;
            _decoder.Failed += OnPlaybackEnded;
            _decoder.Play();

            // A seek before the first frame is a start position: the worker fast-forwards
            // from the beginning of the clip instead of presenting frame zero first.
            if (startSeconds > 0)
            {
                _decoder.SeekTo(startSeconds);
            }

            // The surface stays hidden until the first decoded frame arrives, so the
            // still image remains untouched while decoding starts up (no visual pop).
            PlayBadge.IsVisible = false;
            IsPlaying = true;
            PlaybackStarted?.Invoke(this, EventArgs.Empty);
            PlaybackStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoView), nameof(PlayAsync), e);
            CleanupSession();
            ReportPlaybackUnavailable();
        }
        finally
        {
            _isSessionBusy = false;
        }
    }

    /// <summary>
    /// Stops playback and releases all playback resources, returning to the cover image.
    /// The last decoded frame is cleared so it can never flash up when the surface is
    /// shown again (e.g. when replaying or when the next motion photo has a different
    /// video resolution).
    /// </summary>
    public void Stop()
    {
        var wasPlaying = IsPlaying;
        CleanupSession();
        VideoSurface.IsVisible = false;
        VideoSurface.Clear();
        IsPlaying = false;
        if (wasPlaying)
        {
            PlaybackStopped?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnPlayBadgeClicked(object? sender, RoutedEventArgs e)
    {
        _ = PlayAsync().ConfigureAwait(false);
    }

    private void OnPlaybackEnded(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(FreezeBackToCover);

    private void OnFrameReady(int index, IntPtr bgra, int byteCount, int width, int height) =>
        Dispatcher.UIThread.Invoke(() =>
        {
            var decoder = _decoder;
            if (decoder is null || _isDisposed)
            {
                decoder?.ReleaseBuffer(index);
                return;
            }

            try
            {
                VideoSurface.UpdateFrame(bgra, byteCount, width, height);
                if (!VideoSurface.IsVisible)
                {
                    VideoSurface.IsVisible = true;
                }

                if (!_firstFrameShownInSession)
                {
                    _firstFrameShownInSession = true;
                    FirstFrameShown?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                decoder.ReleaseBuffer(index);
            }
        });

    /// <summary>
    /// Leaves the still image and its badge in place and tells the host that nothing could
    /// be played, so a failed start is never mistaken for a working (but silent) click.
    /// </summary>
    private void ReportPlaybackUnavailable()
    {
        PlayBadge.IsVisible = true;
        IsPlaying = false;
        PlaybackUnavailable?.Invoke(this, EventArgs.Empty);
    }

    private void FreezeBackToCover()
    {
        if (!IsPlaying)
        {
            return;
        }

        Stop();
        // Keep the badge visible so the clip can be replayed
        PlayBadge.IsVisible = true;
    }

    private void CleanupSession()
    {
        var decoder = _decoder;
        _decoder = null;
        if (decoder is not null)
        {
            decoder.FrameReady -= OnFrameReady;
            decoder.Ended -= OnPlaybackEnded;
            decoder.Failed -= OnPlaybackEnded;
            decoder.Dispose();
        }

        _videoStream?.Dispose();
        _videoStream = null;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        PlayBadge.Click -= OnPlayBadgeClicked;
        _uiShownSubscription?.Dispose();
        _uiShownSubscription = null;
        Stop();
        VideoSurface.Clear();
        GC.SuppressFinalize(this);
    }
}