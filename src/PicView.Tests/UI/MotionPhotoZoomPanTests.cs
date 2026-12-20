using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PicView.Avalonia.Functions;
using PicView.Avalonia.Views.UC;
using PicView.Core.ImageDecoding;
using PicView.Core.Keybindings;
using PicView.Core.Localization;
using PicView.Core.Models;
using PicView.Core.MotionPhoto;
using PicView.Core.ViewModels;
using PicView.Tests.MotionPhoto;
using PicView.Tests.WindowBehavior;
using static PicView.Tests.UI.TabViewsHarness;

namespace PicView.Tests.UI;

/// <summary>
/// A playing motion photo stays zoomable and pannable like a still: the clip's video overlay must
/// not take the pointer away from the zoom/pan control. And its transport bar answers the
/// ToggleMotionPhotoControls Action, which comes through the tab's NavigableView.
/// </summary>
[Collection("Sequential")]
public class MotionPhotoZoomPanTests
{
    public MotionPhotoZoomPanTests()
    {
        SetDefaults();
        TranslationManager.Init();
    }

    [AvaloniaFact]
    public void WhileAPhotoPlays_ZoomPanControlStaysEnabled()
    {
        WithPlayingMotionPhoto((_, _, viewer) =>
        {
            // Pointer panning is delivered through the zoom/pan control's own input handlers,
            // which a disabled control never receives. It must stay enabled while the clip plays.
            Assert.True(viewer.ZoomPanControl.IsEnabled,
                "zoom/pan control is disabled while the motion photo plays");
        });
    }

    [AvaloniaFact]
    public void ToggleMotionPhotoControlsAction_ReachesTheViewer_AndTogglesTheBar()
    {
        WithPlayingMotionPhoto((window, vm, viewer) =>
        {
            Assert.False(viewer.MotionPhotoControls.IsHidden);

            // The tab's CurrentView is the NavigableView, with the viewer in its slot
            var actions = new FunctionsMapper(vm, window);

            actions.Run(Actions.ToggleMotionPhotoControls).GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            Assert.True(viewer.MotionPhotoControls.IsHidden);

            actions.Run(Actions.ToggleMotionPhotoControls).GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            Assert.False(viewer.MotionPhotoControls.IsHidden);
        });
    }

    /// <summary>Shows a motion photo in a window, as the app does, and starts its clip.</summary>
    private static void WithPlayingMotionPhoto(Action<TestMainWindow, MainWindowViewModel, ImageViewer> test)
    {
        MotionPhotoFixtures.SkipUnlessNativeAvailable();
        if (!File.Exists(MotionPhotoFixtures.SampleVideoPath))
        {
            Assert.Skip("sample video missing");
        }

        WithWindow((window, vm, tab) =>
        {
            var directory = MotionPhotoFixtures.CreateTempDirectory();
            try
            {
                var videoBytes = File.ReadAllBytes(MotionPhotoFixtures.SampleVideoPath);
                var file = MotionPhotoFixtures.CreateEmbeddedMotionPhoto(directory, "pan.jpg", videoBytes,
                    MotionPhotoFixtures.NewStandardXmp(videoBytes.Length));
                var info = MotionPhotoDetector.TryDetect(file, null);
                Assert.NotNull(info);

                var model = new ImageModel
                {
                    FileInfo = file,
                    Image = new WriteableBitmap(new PixelSize(800, 600), new Vector(96, 96)),
                    ImageType = ImageType.MotionPhoto,
                    MotionPhoto = info,
                    PixelWidth = 800,
                    PixelHeight = 600
                };
                tab.Display(model);

                // Host the tab's view in the window so its controls are laid out and hit-testable
                var nav = Assert.IsType<NavigableView>(ViewOf(tab));
                window.Width = 800;
                window.Height = 600;
                window.Content = nav;
                Settle(window);

                var viewer = Assert.IsType<ImageViewer>(ViewerOf(tab));

                // The app calls this from its fit subscription when the image is fitted to the window
                viewer.UpdateMotionPhoto(tab);
                Settle(window);
                Assert.True(viewer.MotionPhotoView.IsMotionPhotoActive, "motion photo overlay is not active");

                // The sample is 0.37 s long: loop it so it does not finish (and take the bar with it) mid-test
                viewer.MotionPhotoView.IsLoopEnabled = true;

                // Start the clip if autoplay did not already
                if (!viewer.MotionPhotoView.IsPlaying)
                {
                    viewer.ToggleMotionPhotoPlayPause();
                }

                WaitUntil(() => viewer.MotionPhotoView.IsPlaying);
                Assert.True(viewer.MotionPhotoView.IsPlaying, "playback never started");

                test(window, vm, viewer);
            }
            finally
            {
                MotionPhotoFixtures.DeleteDirectory(directory);
            }
        });
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
    }
}
