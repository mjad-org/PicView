using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace PicView.Avalonia.Views.UC;

/// <summary>
/// Transport bar for motion photo playback: a scrub slider over the clip, play/pause,
/// playback speed (0.25x, 0.5x, 1x, 1.5x) and a repeat toggle.
/// <para>
/// The bar is a view over a <see cref="MotionPhotoView"/> and is attached to whichever view
/// is playing (the main image or the side-by-side one), because only one clip plays at a
/// time. It samples the position on a timer instead of subscribing to every decoded frame,
/// which keeps the UI updates independent of the frame rate.
/// </para>
/// </summary>
public partial class MotionPhotoControls : UserControl
{
    /// <summary>How often the position display and slider are refreshed.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(60);

    /// <summary>
    /// How long the slider holds a dragged value before the seek is applied. Dragging across
    /// the bar otherwise restarts decoding for every pixel it passes over.
    /// </summary>
    private static readonly TimeSpan ScrubDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>How long a dragged value stays pinned while its seek is applied.</summary>
    private static readonly TimeSpan ScrubTimeout = TimeSpan.FromMilliseconds(800);

    /// <summary>How close the reported position must come to a seek target to release the slider.</summary>
    private const double ScrubToleranceSeconds = 0.15;

    private readonly DispatcherTimer _pollTimer = new() { Interval = PollInterval };
    private readonly DispatcherTimer _scrubTimer = new() { Interval = ScrubDelay };
    private readonly List<Button> _speedButtons = [];
    private MotionPhotoView? _view;
    private double _draggedSeconds;
    private long _scrubRequestedAt;
    private bool _isDragging;
    private bool _updatingSlider;
    private bool _showTenths;

    public MotionPhotoControls()
    {
        InitializeComponent();

        _speedButtons.AddRange([Speed025Button, Speed05Button, Speed10Button, Speed15Button]);

        _pollTimer.Tick += OnPollTick;
        _scrubTimer.Tick += OnScrubSettled;
        PlayPauseButton.Click += OnPlayPauseClicked;
        LoopButton.Click += OnLoopClicked;
        foreach (var button in _speedButtons)
        {
            button.Click += OnSpeedClicked;
        }

        PositionSlider.AddHandler(RangeBase.ValueChangedEvent, OnSliderValueChanged);
    }

    /// <summary>
    /// Binds the bar to <paramref name="view"/> and shows it. Passing null hides the bar.
    /// </summary>
    public void Attach(MotionPhotoView? view)
    {
        if (ReferenceEquals(view, _view))
        {
            if (view is not null)
            {
                IsVisible = true;
                _pollTimer.Start();
                Refresh();
            }

            return;
        }

        Detach();
        if (view is null)
        {
            return;
        }

        _view = view;
        view.PlaybackStateChanged += OnPlaybackStateChanged;
        IsVisible = true;
        _pollTimer.Start();
        Refresh();
    }

    /// <summary>Unbinds the bar and hides it.</summary>
    public void Detach()
    {
        if (_view is not null)
        {
            _view.PlaybackStateChanged -= OnPlaybackStateChanged;
            _view = null;
        }

        _pollTimer.Stop();
        _scrubTimer.Stop();
        _isDragging = false;
        IsVisible = false;
    }

    /// <summary>Re-reads everything the bar displays from the attached view.</summary>
    private void Refresh()
    {
        var view = _view;
        if (view is null)
        {
            return;
        }

        var duration = Math.Max(view.Duration, 0);

        // Motion photo clips are a couple of seconds long, where whole seconds would barely
        // move; their times are shown to a tenth instead.
        _showTenths = duration is > 0 and < 10;
        DurationText.Text = FormatTime(duration, _showTenths);
        PositionSlider.IsEnabled = duration > 0;
        UpdatePlayPauseIcon(view.IsPlaying && !view.IsPaused);
        UpdateSpeedButtons(view.PlaybackSpeed);
        UpdateLoopButton(view.IsLoopEnabled);

        if (duration > 0 && Math.Abs(PositionSlider.Maximum - duration) > 0.01)
        {
            _updatingSlider = true;
            PositionSlider.Maximum = duration;
            _updatingSlider = false;
        }

        var position = view.Position;
        if (_isDragging)
        {
            // Hold the dragged value on the slider until the decoder lands on it, or until
            // the request has clearly been dropped (e.g. a seek clamped to the clip end).
            var settled = Math.Abs(position - _draggedSeconds) <= ScrubToleranceSeconds;
            var expired = Stopwatch.GetElapsedTime(_scrubRequestedAt) > ScrubTimeout;
            if (!settled && !expired)
            {
                return;
            }

            _isDragging = false;
        }

        SetSliderValue(position);
        PositionText.Text = FormatTime(position, _showTenths);
    }

    private void SetSliderValue(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        _updatingSlider = true;
        PositionSlider.Value = Math.Clamp(seconds, PositionSlider.Minimum, PositionSlider.Maximum);
        _updatingSlider = false;
    }

    private void OnPollTick(object? sender, EventArgs e) => Refresh();

    private void OnPlaybackStateChanged(object? sender, EventArgs e) => Refresh();

    private void OnPlayPauseClicked(object? sender, RoutedEventArgs e)
    {
        _view?.TogglePlayPause();
        Refresh();
    }

    private void OnLoopClicked(object? sender, RoutedEventArgs e)
    {
        var view = _view;
        if (view is null)
        {
            return;
        }

        view.IsLoopEnabled = !view.IsLoopEnabled;
        UpdateLoopButton(view.IsLoopEnabled);
    }

    private void OnSpeedClicked(object? sender, RoutedEventArgs e)
    {
        var view = _view;
        if (view is null || sender is not Button { Tag: string tag } ||
            !double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
        {
            return;
        }

        view.PlaybackSpeed = speed;
        UpdateSpeedButtons(view.PlaybackSpeed);
    }

    private void OnSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _view is null)
        {
            return;
        }

        // Dragging: show the target time immediately and apply it once the drag settles.
        _draggedSeconds = e.NewValue;
        _isDragging = true;
        _scrubRequestedAt = Stopwatch.GetTimestamp();
        PositionText.Text = FormatTime(_draggedSeconds, _showTenths);
        _scrubTimer.Stop();
        _scrubTimer.Start();
    }

    private void OnScrubSettled(object? sender, EventArgs e)
    {
        _scrubTimer.Stop();
        if (_view is null)
        {
            return;
        }

        _scrubRequestedAt = Stopwatch.GetTimestamp();
        _view.SeekTo(_draggedSeconds);
    }

    private void UpdatePlayPauseIcon(bool isPlaying)
    {
        PlayIcon.IsVisible = !isPlaying;
        PauseIcon.IsVisible = isPlaying;
    }

    private void UpdateSpeedButtons(double speed)
    {
        foreach (var button in _speedButtons)
        {
            var isActive = button.Tag is string tag &&
                           double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                           Math.Abs(value - speed) < 0.001;
            button.Classes.Set("active", isActive);
        }
    }

    private void UpdateLoopButton(bool isLoopEnabled) =>
        LoopButton.Classes.Set("active", isLoopEnabled);

    /// <summary>
    /// Formats seconds as m:ss (or h:mm:ss for clips over an hour), with a tenth of a second
    /// for short clips where whole seconds are too coarse to be useful.
    /// </summary>
    private static string FormatTime(double seconds, bool showTenths)
    {
        if (double.IsNaN(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var time = TimeSpan.FromSeconds(seconds);
        if (showTenths)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{time.Minutes}:{time.Seconds:00}.{time.Milliseconds / 100}");
        }

        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");
    }
}