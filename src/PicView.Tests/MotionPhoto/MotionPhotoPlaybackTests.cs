using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PicView.Avalonia.MotionPhoto;
using PicView.Avalonia.Views.UC;
using PicView.Core.ImageDecoding;
using PicView.Core.Localization;
using PicView.Core.Models;
using PicView.Core.MotionPhoto;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace PicView.Tests.MotionPhoto;

/// <summary>
/// The pacing math behind playback speed and pause: the transport bar shows a position that
/// must not jump when the speed changes and must stand still while paused.
/// </summary>
public class MotionPhotoPlaybackClockTests
{
    private double _now;

    private MotionPhotoPlaybackClock CreateClock() => new(() => _now);

    [Fact]
    public void Elapsed_AdvancesWithWallClock()
    {
        var clock = CreateClock();
        clock.Start();
        _now += 2;

        Assert.Equal(2, clock.Elapsed, 3);
    }

    [Fact]
    public void Pause_FreezesElapsed_AndResumeContinuesFromThere()
    {
        var clock = CreateClock();
        clock.Start();
        _now += 1.5;
        clock.Pause();
        _now += 10;

        Assert.Equal(1.5, clock.Elapsed, 3);

        clock.Resume();
        _now += 0.5;

        Assert.Equal(2.0, clock.Elapsed, 3);
    }

    [Fact]
    public void FasterSpeed_AdvancesElapsedFaster()
    {
        var clock = CreateClock();
        clock.Start(1.5);
        _now += 2;

        Assert.Equal(3.0, clock.Elapsed, 3);
    }

    [Fact]
    public void SetSpeed_KeepsThePlayheadWhereItIs()
    {
        var clock = CreateClock();
        clock.Start();
        _now += 2;
        clock.SetSpeed(0.25);

        // The two seconds already played stay two seconds; only what follows slows down
        Assert.Equal(2.0, clock.Elapsed, 3);

        _now += 4;

        Assert.Equal(3.0, clock.Elapsed, 3);
    }

    [Theory]
    [InlineData(0, MotionPhotoPlaybackClock.MinimumSpeed)]
    [InlineData(-5, MotionPhotoPlaybackClock.MinimumSpeed)]
    [InlineData(100, MotionPhotoPlaybackClock.MaximumSpeed)]
    [InlineData(double.NaN, 1.0)]
    public void Clamp_NormalizesUnsupportedRates(double requested, double expected) =>
        Assert.Equal(expected, MotionPhotoPlaybackClock.Clamp(requested), 3);
}

/// <summary>
/// Integration tests for the playback controls the transport bar drives: duration reporting,
/// seeking, playback speed and looping. Like the other decoder tests they need the bundled
/// native library, and are skipped when it has not been built.
/// </summary>
public class MotionPhotoDecoderPlaybackTests
{
    private static MotionPhotoDecoder CreateDecoder(FileStream stream)
    {
        MotionPhotoFixtures.SkipUnlessNativeAvailable();
        if (!File.Exists(MotionPhotoFixtures.SampleVideoPath))
        {
            Assert.Skip("sample video missing");
        }

        var decoder = MotionPhotoDecoder.Create(stream);
        Assert.NotNull(decoder);
        return decoder!;
    }

    /// <summary>Outcome of playing the sample clip once.</summary>
    private readonly record struct PlaybackRun(TimeSpan Elapsed, double Duration, int Frames);

    /// <summary>Runs the clip to its end, releasing every frame, and reports how long that took.</summary>
    private static PlaybackRun PlayToEnd(double speed)
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        using var finished = new ManualResetEventSlim(false);
        var frames = 0;

        decoder.PlaybackSpeed = speed;
        decoder.FrameReady += (index, _, _, _, _) =>
        {
            Interlocked.Increment(ref frames);
            decoder.ReleaseBuffer(index);
        };
        decoder.Ended += (_, _) => finished.Set();
        decoder.Failed += (_, _) => finished.Set();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        decoder.Play();
        Assert.True(finished.Wait(TimeSpan.FromSeconds(30)), $"playback at {speed}x did not finish");

        return new PlaybackRun(stopwatch.Elapsed, decoder.Duration, frames);
    }

    private static bool SpinUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return condition();
    }

    [Fact]
    public void Decoder_ReportsDurationAndStartsAtZero()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);

        Assert.True(decoder.Duration > 0.1, $"duration was {decoder.Duration}");
        Assert.Equal(0, decoder.Position);
    }

    [Fact]
    public void Decoder_Seek_LandsOnTheRequestedPosition()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        decoder.FrameReady += (index, _, _, _, _) => decoder.ReleaseBuffer(index);

        decoder.Play();
        var target = decoder.Duration * 0.5;
        decoder.SeekTo(target);

        Assert.True(SpinUntil(() => decoder.Position >= target - 0.05, TimeSpan.FromSeconds(15)),
            $"position never reached the seek target, ended at {decoder.Position}");
        Assert.InRange(decoder.Position, target - 0.05, target + 0.15);
    }

    [Fact]
    public void Decoder_SeekToEnd_DoesNotHangOrThrow()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        using var finished = new ManualResetEventSlim(false);
        decoder.FrameReady += (index, _, _, _, _) => decoder.ReleaseBuffer(index);
        decoder.Ended += (_, _) => finished.Set();
        decoder.Failed += (_, _) => finished.Set();

        decoder.Play();
        decoder.SeekTo(decoder.Duration + 5);

        Assert.True(finished.Wait(TimeSpan.FromSeconds(15)), "seeking past the end never ended playback");
        Assert.True(decoder.Position <= decoder.Duration + 0.1);
    }

    [Fact]
    public void Decoder_SeekWhilePaused_ResumesAndShowsTheScrubbedFrame()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        decoder.FrameReady += (index, _, _, _, _) => decoder.ReleaseBuffer(index);

        decoder.Play();
        Assert.True(SpinUntil(() => decoder.Position > 0, TimeSpan.FromSeconds(10)), "playback never started");
        decoder.Pause();
        Assert.True(SpinUntil(() => decoder.IsPaused, TimeSpan.FromSeconds(5)));

        var target = decoder.Duration * 0.25;
        decoder.SeekTo(target);

        Assert.True(SpinUntil(() => Math.Abs(decoder.Position - target) <= 0.2, TimeSpan.FromSeconds(15)),
            $"seeking a paused clip did not move the position, ended at {decoder.Position}");
        Assert.False(decoder.IsPaused);
    }

    [Fact]
    public void Decoder_QuarterSpeedTakesAboutFourTimesAsLong()
    {
        var normal = PlayToEnd(1.0);
        var quarter = PlayToEnd(0.25);

        // The sample clip is a fraction of a second long, so the measured ratio is checked
        // with a wide margin: what matters is that the pacing honours the rate, not that it
        // hits 4.0 exactly on a busy machine.
        Assert.True(normal.Elapsed.TotalSeconds > normal.Duration * 0.5,
            $"1x playback did not pace itself to the clip ({normal.Elapsed.TotalSeconds:0.00}s for {normal.Duration:0.00}s)");
        Assert.True(quarter.Elapsed.TotalSeconds > normal.Elapsed.TotalSeconds * 2,
            $"0.25x took {quarter.Elapsed.TotalSeconds:0.00}s against {normal.Elapsed.TotalSeconds:0.00}s at 1x");
        Assert.True(quarter.Frames > 0, "no frames were decoded");
    }

    [Fact]
    public void Decoder_Loop_RestartsInsteadOfEnding()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        using var looped = new ManualResetEventSlim(false);
        var ended = false;

        decoder.Loop = true;
        decoder.FrameReady += (index, _, _, _, _) => decoder.ReleaseBuffer(index);
        decoder.Looped += (_, _) => looped.Set();
        decoder.Ended += (_, _) => ended = true;

        decoder.Play();

        Assert.True(looped.Wait(TimeSpan.FromSeconds(30)), "looping never restarted the clip");
        Assert.False(ended, "playback ended even though looping is enabled");
    }

    [Fact]
    public void Decoder_WithoutLoop_Ends()
    {
        using var stream = File.OpenRead(MotionPhotoFixtures.SampleVideoPath);
        using var decoder = CreateDecoder(stream);
        using var finished = new ManualResetEventSlim(false);
        var looped = false;

        decoder.FrameReady += (index, _, _, _, _) => decoder.ReleaseBuffer(index);
        decoder.Ended += (_, _) => finished.Set();
        decoder.Looped += (_, _) => looped = true;

        decoder.Play();

        Assert.True(finished.Wait(TimeSpan.FromSeconds(30)), "playback never ended");
        Assert.False(looped);
    }
}

/// <summary>
/// The transport bar itself: how it presents itself when attached to a motion photo view and
/// what its buttons do to that view. Playback is not started here, so these run without the
/// native decoder.
/// </summary>
[Collection("Sequential")]
public class MotionPhotoControlsTests
{
    /// <summary>
    /// Hosts a bar and a view in a window, the way the image viewer does. [AvaloniaFact] runs
    /// the test body on the dispatcher thread, so the controls can be driven directly.
    /// </summary>
    private static (MotionPhotoControls Controls, MotionPhotoView View) ShowBar()
    {
        var view = new MotionPhotoView();
        var controls = new MotionPhotoControls();
        var window = new Window { Content = new Panel { Children = { view, controls } } };
        window.Show();
        controls.Attach(view);
        return (controls, view);
    }

    private static T Find<T>(MotionPhotoControls controls, string name) where T : Control =>
        controls.FindControl<T>(name)!;

    private static void Click(Control control) => control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void Attach_ShowsTheBar_AndDetachHidesIt()
    {
        var (controls, _) = ShowBar();

        Assert.True(controls.IsVisible);

        controls.Detach();

        Assert.False(controls.IsVisible);
    }

    [AvaloniaFact]
    public void Attach_WithNoClip_LeavesTheSliderDisabled()
    {
        var (controls, _) = ShowBar();

        Assert.False(Find<Slider>(controls, "PositionSlider").IsEnabled);
        Assert.Equal("0:00", Find<TextBlock>(controls, "DurationText").Text);
        Assert.Equal("0:00", Find<TextBlock>(controls, "PositionText").Text);
    }

    [AvaloniaFact]
    public void SpeedButtons_SetTheRateAndMarkTheActiveChoice()
    {
        var (controls, view) = ShowBar();
        var fast = Find<Button>(controls, "Speed15Button");
        var half = Find<Button>(controls, "Speed05Button");

        Click(fast);

        Assert.Equal(1.5, view.PlaybackSpeed, 3);
        Assert.True(fast.Classes.Contains("active"));
        Assert.False(half.Classes.Contains("active"));

        Click(half);

        Assert.Equal(0.5, view.PlaybackSpeed, 3);
        Assert.True(half.Classes.Contains("active"));
        Assert.False(fast.Classes.Contains("active"));
    }

    [AvaloniaFact]
    public void LoopButton_TogglesRepeatAndShowsItsState()
    {
        var (controls, view) = ShowBar();
        var loop = Find<Button>(controls, "LoopButton");

        Assert.False(view.IsLoopEnabled);
        Assert.False(loop.Classes.Contains("active"));

        Click(loop);

        Assert.True(view.IsLoopEnabled);
        Assert.True(loop.Classes.Contains("active"));

        Click(loop);

        Assert.False(view.IsLoopEnabled);
        Assert.False(loop.Classes.Contains("active"));
    }

    [AvaloniaFact]
    public void PlayPauseButton_TogglesBetweenPlayAndPauseIcons()
    {
        var (controls, _) = ShowBar();

        // Nothing is playing, so the button offers playback
        Assert.True(Find<AvaloniaPath>(controls, "PlayIcon").IsVisible);
        Assert.False(Find<AvaloniaPath>(controls, "PauseIcon").IsVisible);
    }

    [AvaloniaFact]
    public void Scrubbing_WhileNothingIsPlaying_DoesNotThrow()
    {
        var (controls, view) = ShowBar();

        Find<Slider>(controls, "PositionSlider").Value = 3;

        Assert.Equal(0, view.Position);
    }

    /// <summary>Hosts a bar that tracks pointer activity over a tracking area, as the viewer does.</summary>
    private static (MotionPhotoControls Controls, Border Area) ShowTrackedBar()
    {
        var view = new MotionPhotoView();
        var controls = new MotionPhotoControls();
        // Laid out like the viewer's copy, so it does not cover the tracking area
        controls.HorizontalAlignment = HorizontalAlignment.Center;
        controls.VerticalAlignment = VerticalAlignment.Bottom;
        var area = new Border { Background = Brushes.Transparent };
        var window = new Window { Content = new Panel { Children = { view, controls, area } } };
        window.Show();
        controls.Attach(view, area);
        return (controls, area);
    }

    private static void MovePointerOver(Control area)
    {
        var window = (Window)TopLevel.GetTopLevel(area)!;
        window.MouseMove(new Point(10, 10));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void IdleTimeout_FadesTheBarOut_AndPointerMovementBringsItBack()
    {
        var (controls, area) = ShowTrackedBar();

        Assert.False(controls.IsHidden);

        // The poll timer that runs this in the app does not tick under the headless dispatcher,
        // so time is moved on and the check driven here
        controls.BackdateActivity(TimeSpan.FromSeconds(11));
        controls.FadeOutIfIdle();

        Assert.True(controls.IsHidden);
        Assert.False(controls.IsHitTestVisible);

        MovePointerOver(area);

        Assert.False(controls.IsHidden);
        Assert.True(controls.IsHitTestVisible);
    }

    [AvaloniaFact]
    public void IdleTimeout_IsResetByPointerMovement()
    {
        var (controls, area) = ShowTrackedBar();

        controls.BackdateActivity(TimeSpan.FromSeconds(11));
        MovePointerOver(area); // restarts the countdown
        controls.FadeOutIfIdle();

        Assert.False(controls.IsHidden);

        controls.BackdateActivity(TimeSpan.FromSeconds(11));
        controls.FadeOutIfIdle();

        Assert.True(controls.IsHidden);
    }

    [AvaloniaFact]
    public void HideButton_HidesTheBar_AndAnExplicitHideOutranksPointerMovement()
    {
        var (controls, area) = ShowTrackedBar();
        var hide = Find<Button>(controls, "HideButton");

        Click(hide);
        Dispatcher.UIThread.RunJobs();

        Assert.True(controls.IsHidden);
        Assert.False(controls.IsHitTestVisible);

        MovePointerOver(area);

        Assert.True(controls.IsHidden);

        controls.Toggle();

        Assert.False(controls.IsHidden);
        Assert.True(controls.IsHitTestVisible);
    }

    [AvaloniaFact]
    public void Toggle_HidesTheBarOutright_WhenItIsShowing()
    {
        var (controls, _) = ShowTrackedBar();

        controls.Toggle();

        Assert.True(controls.IsHidden);
        Assert.False(controls.IsHitTestVisible);
    }

    [AvaloniaFact]
    public void AttachingAShownClip_AfterAnExplicitHide_ShowsTheBarAgain()
    {
        var (controls, area) = ShowTrackedBar();

        controls.Toggle();
        Assert.True(controls.IsHidden);

        controls.Detach();
        controls.Attach(new MotionPhotoView(), area);

        Assert.True(controls.IsVisible);
        Assert.False(controls.IsHidden);
        Assert.True(controls.IsHitTestVisible);
    }
}
/// <summary>
/// Drives the whole feature the way the viewer does: a motion photo is loaded into a
/// <see cref="MotionPhotoView"/>, its clip plays through the bundled decoder, and the
/// transport bar reflects and controls that playback. Needs the native decoder, so it is
/// skipped when the library has not been built.
/// </summary>
[Collection("Sequential")]
public class MotionPhotoTransportEndToEndTests
{
    /// <summary>The view reads autoplay behaviour from the shared settings, so they need defaults.</summary>
    public MotionPhotoTransportEndToEndTests()
    {
        TranslationManager.Init();
        SetDefaults();
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }
    }

    private static MotionPhotoView CreatePlayingView(out Window window)
    {
        MotionPhotoFixtures.SkipUnlessNativeAvailable();
        if (!File.Exists(MotionPhotoFixtures.SampleVideoPath))
        {
            Assert.Skip("sample video missing");
        }

        var videoBytes = File.ReadAllBytes(MotionPhotoFixtures.SampleVideoPath);
        var directory = MotionPhotoFixtures.CreateTempDirectory();
        var file = MotionPhotoFixtures.CreateEmbeddedMotionPhoto(directory, "transport-test.jpg", videoBytes,
            MotionPhotoFixtures.NewStandardXmp(videoBytes.Length));

        var info = MotionPhotoDetector.TryDetect(file, null);
        Assert.NotNull(info);

        var view = new MotionPhotoView();
        var controls = new MotionPhotoControls();
        window = new Window { Content = new Panel { Children = { view, controls } } };
        window.Show();
        controls.Attach(view);

        var model = new ImageModel { FileInfo = file, ImageType = ImageType.MotionPhoto, MotionPhoto = info };
        view.OnImageChanged(model);

        // Autoplay may already have started the clip; either way, wait until it is running
        var play = view.PlayAsync();
        while (!play.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }

        PumpUntil(() => view.IsPlaying, TimeSpan.FromSeconds(10));
        Assert.True(view.IsPlaying, "playback never started");

        return view;
    }

    [AvaloniaFact]
    public void PlayingAMotionPhoto_ShowsDurationAndAdvancingPosition()
    {
        var view = CreatePlayingView(out var window);
        try
        {
            Assert.True(view.IsPlaying);
            PumpUntil(() => view.Position > 0.05, TimeSpan.FromSeconds(10));

            var controls = window.Content is Panel panel
                ? panel.Children.OfType<MotionPhotoControls>().Single()
                : throw new InvalidOperationException("transport bar missing");

            Assert.True(controls.IsVisible);
            Assert.True(view.Duration > 0.1, $"duration was {view.Duration}");
            Assert.True(view.Position > 0.05, $"position stayed at {view.Position}");

            var slider = controls.FindControl<Slider>("PositionSlider")!;
            var durationText = controls.FindControl<TextBlock>("DurationText")!;
            Assert.True(slider.IsEnabled);
            Assert.Equal(view.Duration, slider.Maximum, 1);
            Assert.NotEqual("0:00", durationText.Text);
            Assert.True(slider.Value > 0);
        }
        finally
        {
            view.Stop();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ScrubSlider_SeedsPlaybackAtThatPosition()
    {
        var view = CreatePlayingView(out var window);
        try
        {
            var controls = ((Panel)window.Content!).Children.OfType<MotionPhotoControls>().Single();
            var slider = controls.FindControl<Slider>("PositionSlider")!;
            var target = view.Duration * 0.5;

            PumpUntil(() => slider.IsEnabled && slider.Maximum > 0, TimeSpan.FromSeconds(10));
            slider.Value = target;

            // The bar debounces a drag before seeking, then waits for the decoder to land
            PumpUntil(() => Math.Abs(view.Position - target) <= 0.2, TimeSpan.FromSeconds(15));

            Assert.InRange(view.Position, target - 0.2, target + 0.3);
        }
        finally
        {
            view.Stop();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void PauseButton_StopsThePositionFromAdvancing()
    {
        var view = CreatePlayingView(out var window);
        try
        {
            var controls = ((Panel)window.Content!).Children.OfType<MotionPhotoControls>().Single();
            PumpUntil(() => view.Position > 0.05, TimeSpan.FromSeconds(10));

            var playPause = controls.FindControl<Button>("PlayPauseButton")!;
            playPause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => view.IsPaused, TimeSpan.FromSeconds(5));
            Assert.True(view.IsPaused);

            var frozen = view.Position;
            PumpUntil(() => false, TimeSpan.FromMilliseconds(250));

            Assert.Equal(frozen, view.Position, 2);
        }
        finally
        {
            view.Stop();
            window.Close();
        }
    }
}