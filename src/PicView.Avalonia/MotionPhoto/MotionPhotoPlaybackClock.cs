using System.Diagnostics;
using PicView.Core.DebugTools;

namespace PicView.Avalonia.MotionPhoto;

/// <summary>
/// A monotonic media clock for video playback: it reports how many seconds of the clip
/// have been consumed. Pausing freezes it, resuming continues from the frozen point and
/// changing the speed re-bases it at the current position, so a speed change never makes
/// playback jump forwards or backwards.
/// <para>
/// All state is mutated by a single thread (the decoder worker), which keeps the pacing
/// math free of locking. <paramref name="now"/> is injectable so the behaviour can be
/// verified without real time passing.
/// </para>
/// </summary>
internal sealed class MotionPhotoPlaybackClock
{
    /// <summary>Slowest supported playback rate.</summary>
    internal const double MinimumSpeed = 0.1;

    /// <summary>Fastest supported playback rate.</summary>
    internal const double MaximumSpeed = 4.0;

    private readonly Func<double> _now;
    private double _mediaAtMark;
    private double _clockAtMark;
    private double _speed = 1.0;
    private bool _running;

    internal MotionPhotoPlaybackClock(Func<double>? now = null) => _now = now ?? DefaultNow;

    /// <summary>Current rate, 1.0 being normal speed.</summary>
    internal double Speed => _speed;

    /// <summary>Whether time is advancing; false while paused or before <see cref="Start"/>.</summary>
    internal bool IsRunning => _running;

    /// <summary>Seconds of media consumed since <see cref="Start"/> (frozen while paused).</summary>
    internal double Elapsed => _running ? _mediaAtMark + (_now() - _clockAtMark) * _speed : _mediaAtMark;

    /// <summary>Restarts the clock at zero media seconds.</summary>
    internal void Start(double speed = 1.0)
    {
        _speed = Clamp(speed);
        _mediaAtMark = 0;
        _clockAtMark = _now();
        _running = true;
    }

    internal void Pause()
    {
        if (!_running)
        {
            return;
        }

        Seal();
        _running = false;
    }

    internal void Resume()
    {
        if (_running)
        {
            return;
        }

        _clockAtMark = _now();
        _running = true;
    }

    /// <summary>
    /// Changes the rate without moving the playhead. The media already consumed is frozen
    /// into the new baseline, so only time from here on runs at the new speed.
    /// </summary>
    internal void SetSpeed(double speed)
    {
        if (_running)
        {
            Seal();
        }

        _speed = Clamp(speed);
    }

    /// <summary>Normalizes a requested rate into the supported range.</summary>
    internal static double Clamp(double speed) =>
        double.IsFinite(speed) ? Math.Clamp(speed, MinimumSpeed, MaximumSpeed) : 1.0;

    /// <summary>Freezes the media consumed so far and re-bases the wall clock to now.</summary>
    private void Seal()
    {
        _mediaAtMark = Elapsed;
        _clockAtMark = _now();
    }

    private static double DefaultNow() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}
