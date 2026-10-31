using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PicView.Core.DebugTools;

namespace PicView.Avalonia.MotionPhoto;

/// <summary>
/// Decodes a motion photo video into BGRA32 frames using the bundled picview-ffmpeg
/// native library. A single worker thread demuxes and decodes frames, paces them
/// against a presentation clock and hands buffer pointers to subscribers via
/// <see cref="FrameReady"/>. The consumer copies the frame (typically into a
/// WriteableBitmap on the UI thread) and then returns the buffer with
/// <see cref="ReleaseBuffer"/>.
/// <para>
/// Playback is controllable at runtime: <see cref="PlaybackSpeed"/> changes the pacing
/// rate, <see cref="Loop"/> restarts the clip when it ends, and <see cref="SeekTo"/>
/// jumps to a position. Seeking and looping both replay the container from its start,
/// because the native wrapper only exposes sequential decoding, and the clip is then
/// fast-forwarded (decoded without pacing) to the requested time. Motion photo clips are
/// a few seconds long, so that costs a few milliseconds.
/// </para>
/// <para>
/// Lifetime rules: <see cref="FrameReady"/> fires on the worker thread. Disposal must
/// happen on the thread that consumes the frames, which guarantees no frame copy can
/// race with the buffer teardown.
/// </para>
/// </summary>
public sealed class MotionPhotoDecoder : IDisposable
{
    /// <summary>Number of display buffers handed to the consumer in rotation.</summary>
    private const int FrameBufferCount = 3;

    /// <summary>Extra slot decoded into when every display buffer is pending; its frame is dropped.</summary>
    private const int OverflowBufferIndex = FrameBufferCount;

    // FFmpeg retains these callbacks for the lifetime of each native session.
    private static readonly FFmpegService.PvReadCallback ReadCallback = OnNativeRead;
    private static readonly FFmpegService.PvSeekCallback SeekCallback = OnNativeSeek;

    /// <summary>Seek request meaning "no seek pending".</summary>
    private const long NoSeek = -1;

    private readonly Stream _stream;
    private GCHandle _callbackHandle;
    private readonly ConcurrentQueue<int> _freeBuffers = new();
    private readonly ManualResetEventSlim _resumeEvent = new(true);
    private readonly MotionPhotoPlaybackClock _clock = new();

    private IntPtr _session;
    private IntPtr[] _frameBuffers = [];
    private readonly int _frameBufferSize;
    private Thread? _worker;
    private double _startPts = double.NaN;
    private long _positionMillis;
    private long _requestedSeekMillis = NoSeek;
    private int _speedPercent = 100;
    private int _appliedSpeedPercent = 100;
    private int _framesInLoop;
    private volatile bool _loop;
    private volatile bool _stopRequested;
    private volatile bool _isPaused;
    private bool _disposed;
    private int _workerExited;
    private int _releaseOnWorkerExit;
    private int _nativeReleased;

    public int Width { get; }
    public int Height { get; }
    public bool IsPaused => _isPaused;

    /// <summary>
    /// Length of the clip in seconds, or 0 when the container does not declare one
    /// (seeking is then unavailable to callers).
    /// </summary>
    public double Duration { get; private set; }

    /// <summary>Position of the most recently shown frame, in seconds from the start.</summary>
    public double Position => Volatile.Read(ref _positionMillis) / 1000.0;

    /// <summary>
    /// Playback rate, clamped to <see cref="MotionPhotoPlaybackClock.MinimumSpeed"/>..
    /// <see cref="MotionPhotoPlaybackClock.MaximumSpeed"/>. Changing it does not move the
    /// playhead; it only changes how fast the remaining frames are presented.
    /// </summary>
    public double PlaybackSpeed
    {
        get => Volatile.Read(ref _speedPercent) / 100.0;
        set => Volatile.Write(ref _speedPercent, (int)Math.Round(MotionPhotoPlaybackClock.Clamp(value) * 100));
    }

    /// <summary>Whether playback restarts from the beginning when the clip ends.</summary>
    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    /// <summary>
    /// Raised on the worker thread when a frame is ready for display:
    /// (buffer index, pointer to BGRA32 data, byte count, frame width, frame height).
    /// The dimensions are the frame's actual dimensions, which may differ from
    /// <see cref="Width"/>/<see cref="Height"/> (container metadata can disagree with
    /// the decoded size). The buffer stays valid until <see cref="ReleaseBuffer"/> is called.
    /// </summary>
    public event Action<int, IntPtr, int, int, int>? FrameReady;

    /// <summary>Raised on the worker thread when the end of the video is reached.</summary>
    public event EventHandler? Ended;

    /// <summary>
    /// Raised on the worker thread when looping restarted the clip, so callers can reset
    /// their position display.
    /// </summary>
    public event EventHandler? Looped;

    /// <summary>Raised on the worker thread when decoding fails irrecoverably.</summary>
    public event EventHandler? Failed;

    /// <summary>
    /// Opens the video carried by <paramref name="stream"/> (ownership stays with the
    /// caller). Returns null when the stream is not a decodable video.
    /// </summary>
    public static MotionPhotoDecoder? Create(Stream stream)
    {
        if (!FFmpegService.TryInitialize())
        {
            return null;
        }

        var decoder = new MotionPhotoDecoder(stream);
        if (decoder._session != IntPtr.Zero)
        {
            return decoder;
        }

        decoder.Dispose();
        return null;

    }

    private MotionPhotoDecoder(Stream stream)
    {
        _stream = stream;
        _callbackHandle = GCHandle.Alloc(this);
        var opaque = GCHandle.ToIntPtr(_callbackHandle);

        _session = FFmpegService.PvOpen(opaque, ReadCallback, SeekCallback, out var info);
        if (_session == IntPtr.Zero)
        {
            return;
        }

        Width = info.Width;
        Height = info.Height;
        Duration = info.DurationSec > 0 ? info.DurationSec : 0;
        _frameBufferSize = Width * Height * 4;
        _frameBuffers = new IntPtr[FrameBufferCount + 1];
        for (var i = 0; i < _frameBuffers.Length; i++)
        {
            _frameBuffers[i] = Marshal.AllocHGlobal(_frameBufferSize);
            if (i < FrameBufferCount)
            {
                _freeBuffers.Enqueue(i);
            }
        }
    }

    /// <summary>Starts the decode worker. The first frame resets the presentation clock.</summary>
    public void Play()
    {
        if (_worker is not null || _session == IntPtr.Zero || _disposed)
        {
            return;
        }

        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = nameof(MotionPhotoDecoder) };
        _worker.Start();
    }

    public void Pause()
    {
        if (_isPaused || _disposed)
        {
            return;
        }

        _isPaused = true;
        _resumeEvent.Reset();
    }

    public void Resume()
    {
        if (!_isPaused || _disposed)
        {
            return;
        }

        _isPaused = false;
        _resumeEvent.Set();
    }

    /// <summary>
    /// Jumps playback to <paramref name="seconds"/> from the start of the clip, clamped to
    /// its duration. The worker replays the container from the beginning and fast-forwards
    /// to the target, then shows that frame and continues at the current speed. Seeking
    /// resumes a paused session, so scrubbing always lands on a picture.
    /// </summary>
    public void SeekTo(double seconds)
    {
        if (_disposed || _worker is null)
        {
            return;
        }

        var target = Math.Max(0, seconds);
        if (Duration > 0)
        {
            target = Math.Min(target, Duration);
        }

        Volatile.Write(ref _requestedSeekMillis, (long)Math.Round(target * 1000));
        Resume();
    }

    /// <summary>Returns a display buffer to the rotation after its frame has been copied.</summary>
    public void ReleaseBuffer(int index)
    {
        if (index is >= 0 and < FrameBufferCount)
        {
            _freeBuffers.Enqueue(index);
        }
    }

    private void WorkerLoop()
    {
        try
        {
            while (!_stopRequested)
            {
                var seekMillis = Volatile.Read(ref _requestedSeekMillis);
                if (seekMillis != NoSeek)
                {
                    Volatile.Write(ref _requestedSeekMillis, NoSeek);
                    // A newer request supersedes this one; the outer loop picks it up.
                    SeekToMillis(seekMillis);
                    continue;
                }

                if (_isPaused)
                {
                    _clock.Pause();
                    _resumeEvent.Wait();
                    _clock.Resume();
                    continue;
                }

                if (_appliedSpeedPercent != Volatile.Read(ref _speedPercent))
                {
                    _appliedSpeedPercent = Volatile.Read(ref _speedPercent);
                    _clock.SetSpeed(_appliedSpeedPercent / 100.0);
                }

                if (!_freeBuffers.TryDequeue(out var index))
                {
                    // Every display buffer is pending on the consumer: decode into the
                    // overflow buffer instead and drop the frame.
                    index = OverflowBufferIndex;
                }

                var written = FFmpegService.PvDecodeNext(_session, _frameBuffers[index], _frameBufferSize, out var pts, out var frameWidth, out var frameHeight);
                if (written <= 0)
                {
                    if (index != OverflowBufferIndex)
                    {
                        _freeBuffers.Enqueue(index);
                    }

                    if (written is 0)
                    {
                        if (TryRestartForLoop())
                        {
                            continue;
                        }

                        Ended?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        Failed?.Invoke(this, EventArgs.Empty);
                    }

                    break;
                }

                WaitForPresentationTime(pts);
                if (_stopRequested)
                {
                    if (index != OverflowBufferIndex)
                    {
                        _freeBuffers.Enqueue(index);
                    }

                    break;
                }

                if (index == OverflowBufferIndex)
                {
                    continue;
                }

                _framesInLoop++;
                Volatile.Write(ref _positionMillis, (long)Math.Round(pts * 1000));
                FrameReady?.Invoke(index, _frameBuffers[index], written, frameWidth, frameHeight);
            }
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoDecoder), nameof(WorkerLoop), e);
            Failed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            Interlocked.Exchange(ref _workerExited, 1);
            if (Volatile.Read(ref _releaseOnWorkerExit) == 1)
            {
                ReleaseNativeResources();
            }
        }
    }

    /// <summary>
    /// Restarts the clip for looping. Returns false when looping is off, when the caller
    /// asked to stop, or when the container could not be reopened - in which case the
    /// caller falls back to reporting the end of playback.
    /// <para>
    /// A loop that decoded no frames at all is not restarted again: a clip whose first
    /// pass produced nothing would otherwise be replayed forever without ever showing
    /// anything.
    /// </para>
    /// </summary>
    private bool TryRestartForLoop()
    {
        if (!_loop || _stopRequested || _framesInLoop is 0)
        {
            return false;
        }

        if (!ReopenSession())
        {
            return false;
        }

        _framesInLoop = 0;
        Volatile.Write(ref _positionMillis, 0);
        Looped?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Replays the container from its beginning and decodes forward without pacing until
    /// a frame at or past <paramref name="targetMillis"/> is shown, so the surface lands on
    /// the scrubbed position immediately.
    /// </summary>
    private void SeekToMillis(long targetMillis)
    {
        if (!ReopenSession())
        {
            Failed?.Invoke(this, EventArgs.Empty);
            _stopRequested = true;
            return;
        }

        while (!_stopRequested)
        {
            // A newer scrub position or a pause abandons this seek; the outer loop
            // re-enters with the latest state.
            if (Volatile.Read(ref _requestedSeekMillis) != NoSeek || _isPaused)
            {
                return;
            }

            var index = _freeBuffers.TryDequeue(out var free) ? free : OverflowBufferIndex;
            var written = FFmpegService.PvDecodeNext(_session, _frameBuffers[index], _frameBufferSize, out var pts, out var frameWidth, out var frameHeight);
            if (written <= 0)
            {
                if (index != OverflowBufferIndex)
                {
                    _freeBuffers.Enqueue(index);
                }

                // Past the end of the clip: the last shown frame stays on screen and the
                // next decode reports the end of playback (or loops).
                return;
            }

            if (pts * 1000 >= targetMillis)
            {
                _startPts = pts;
                _clock.Start(Volatile.Read(ref _speedPercent) / 100.0);
                _appliedSpeedPercent = Volatile.Read(ref _speedPercent);
                _framesInLoop++;
                Volatile.Write(ref _positionMillis, (long)Math.Round(pts * 1000));
                if (index != OverflowBufferIndex)
                {
                    FrameReady?.Invoke(index, _frameBuffers[index], written, frameWidth, frameHeight);
                }

                return;
            }

            if (index != OverflowBufferIndex)
            {
                _freeBuffers.Enqueue(index);
            }
        }
    }

    /// <summary>
    /// Reopens the native session from the start of the stream, which is how the wrapper
    /// rewinds (it exposes sequential decoding only). The decoded geometry is unchanged,
    /// so the display buffers are reused.
    /// </summary>
    private bool ReopenSession()
    {
        if (_session != IntPtr.Zero)
        {
            FFmpegService.PvClose(_session);
            _session = IntPtr.Zero;
        }

        _startPts = double.NaN;
        if (!_stream.CanSeek)
        {
            return false;
        }

        try
        {
            _stream.Seek(0, SeekOrigin.Begin);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoDecoder), nameof(ReopenSession), e);
            return false;
        }

        var opaque = GCHandle.ToIntPtr(_callbackHandle);
        _session = FFmpegService.PvOpen(opaque, ReadCallback, SeekCallback, out var info);
        if (_session == IntPtr.Zero)
        {
            return false;
        }

        if (info.Width * info.Height * 4 > _frameBufferSize)
        {
            return false;
        }

        if (info.DurationSec > 0)
        {
            Duration = info.DurationSec;
        }

        return true;
    }

    /// <summary>
    /// Blocks until the frame's presentation time relative to the first frame.
    /// Pausing freezes the clock; stopping aborts the wait.
    /// </summary>
    private void WaitForPresentationTime(double pts)
    {
        if (double.IsNaN(_startPts))
        {
            _startPts = pts;
            _clock.Start(Volatile.Read(ref _speedPercent) / 100.0);
            return;
        }

        var deadline = pts - _startPts;
        while (!_stopRequested)
        {
            if (_isPaused)
            {
                _clock.Pause();
                _resumeEvent.Wait();
                _clock.Resume();
                continue;
            }

            var remaining = deadline - _clock.Elapsed;
            switch (remaining)
            {
                case <= 0:
                    return;
                case > 0.005:
                    Thread.Sleep(1);
                    break;
            }
        }
    }

    private static unsafe int OnNativeRead(IntPtr opaque, IntPtr buffer, int size)
    {
        try
        {
            if (GCHandle.FromIntPtr(opaque).Target is not MotionPhotoDecoder decoder || size <= 0)
            {
                return 0;
            }

            return decoder._stream.Read(new Span<byte>(buffer.ToPointer(), size));
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoDecoder), nameof(OnNativeRead), e);
            return -1;
        }
    }

    private static long OnNativeSeek(IntPtr opaque, long offset, int whence)
    {
        try
        {
            if (GCHandle.FromIntPtr(opaque).Target is not MotionPhotoDecoder decoder)
            {
                return -1;
            }

            if (whence == FFmpegService.AvSeekSize)
            {
                return decoder._stream.Length;
            }

            var origin = whence switch
            {
                0 => SeekOrigin.Begin,
                1 => SeekOrigin.Current,
                2 => SeekOrigin.End,
                _ => (SeekOrigin?)null,
            };

            return origin is null ? -1 : decoder._stream.Seek(offset, origin.Value);
        }
        catch (Exception e)
        {
            DebugHelper.LogDebug(nameof(MotionPhotoDecoder), nameof(OnNativeSeek), e);
            return -1;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopRequested = true;
        _resumeEvent.Set();
        GC.SuppressFinalize(this);

        if (_worker is null || _worker.Join(TimeSpan.FromSeconds(5)))
        {
            ReleaseNativeResources();
            return;
        }

        // The worker is still inside native code (e.g. a stalled stream read). Freeing the
        // session, buffers or callback handle now would be a use-after-free, so the worker
        // releases them when it exits. Both sides publish with a full fence before reading
        // the other's flag, so at least one of them sees that cleanup is due.
        DebugHelper.LogDebug(nameof(MotionPhotoDecoder), nameof(Dispose), "worker did not stop in time; deferring cleanup to it");
        Interlocked.Exchange(ref _releaseOnWorkerExit, 1);
        if (Volatile.Read(ref _workerExited) == 1)
        {
            ReleaseNativeResources();
        }
    }

    /// <summary>Frees the native session, frame buffers and callback handle exactly once.</summary>
    private void ReleaseNativeResources()
    {
        if (Interlocked.Exchange(ref _nativeReleased, 1) == 1)
        {
            return;
        }

        if (_session != IntPtr.Zero)
        {
            FFmpegService.PvClose(_session);
            _session = IntPtr.Zero;
        }

        foreach (var buffer in _frameBuffers)
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        _frameBuffers = [];
        if (_callbackHandle.IsAllocated)
        {
            _callbackHandle.Free();
        }

        _resumeEvent.Dispose();
    }
}