using Avalonia.Controls;
using Avalonia.Threading;
using PicView.Avalonia.Views.UC;
using PicView.Core.ImageDecoding;
using PicView.Core.Localization;
using PicView.Core.Models;
using PicView.Core.MotionPhoto;

namespace PicView.Tests.MotionPhoto;

/// <summary>
/// What the viewer does when a file is detected as a motion photo but its video cannot be
/// played. The badge used to be hidden on failure, which made a failed start look like the
/// photo reacting to the click and then doing nothing at all.
/// </summary>
[Collection("Sequential")]
public class MotionPhotoUnplayableTests
{
    public MotionPhotoUnplayableTests()
    {
        TranslationManager.Init();
        SetDefaults();
        // Playback is driven explicitly here, so a failed auto-play must not race the asserts
        Settings.UIProperties.AutoPlayMotionPhotos = false;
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

            Thread.Sleep(5);
        }
    }

    /// <summary>A JPEG whose XMP promises a video, followed by bytes that are not one.</summary>
    private static ImageModel CreateBrokenMotionPhoto(string directory)
    {
        var notAVideo = new byte[4096];
        Random.Shared.NextBytes(notAVideo);
        var file = MotionPhotoFixtures.CreateEmbeddedMotionPhoto(directory, "broken-motion-photo.jpg",
            notAVideo, MotionPhotoFixtures.NewStandardXmp(notAVideo.Length));

        var info = MotionPhotoDetector.TryDetect(file, null);
        Assert.NotNull(info);
        Assert.Equal(MotionPhotoSource.EmbeddedXmp, info!.Source);

        return new ImageModel { FileInfo = file, ImageType = ImageType.MotionPhoto, MotionPhoto = info };
    }

    [AvaloniaFact]
    public void UnreadableVideo_KeepsTheBadge_AndReportsIt()
    {
        var directory = MotionPhotoFixtures.CreateTempDirectory();
        try
        {
            var model = CreateBrokenMotionPhoto(directory);
            var view = new MotionPhotoView();
            var window = new Window { Content = new Panel { Children = { view } } };
            window.Show();

            var reported = 0;
            view.PlaybackUnavailable += (_, _) => reported++;
            view.OnImageChanged(model);

            var badge = view.FindControl<Button>("PlayBadge")!;
            Assert.True(badge.IsVisible, "the badge should be offered for a detected motion photo");

            var play = view.PlayAsync();
            while (!play.IsCompleted)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }

            PumpUntil(() => reported > 0, TimeSpan.FromSeconds(5));

            Assert.Equal(1, reported);
            Assert.False(view.IsPlaying);
            Assert.True(badge.IsVisible, "a failed start must not take the badge away");
            Assert.True(view.IsVisible, "the overlay stays, this file is still a motion photo");

            window.Close();
        }
        finally
        {
            MotionPhotoFixtures.DeleteDirectory(directory);
        }
    }

    [AvaloniaFact]
    public void ImageOnlyLivp_IsNotMarkedAsAMotionPhoto()
    {
        var directory = MotionPhotoFixtures.CreateTempDirectory();
        try
        {
            var livp = MotionPhotoFixtures.CreateLivpImageOnly(directory, "IMG_7000.livp", [1, 2, 3, 4]);

            Assert.False(MotionPhotoDetector.HasLivpVideoEntry(livp));
            Assert.Null(MotionPhotoDetector.TryDetect(livp, null));
        }
        finally
        {
            MotionPhotoFixtures.DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// The shape of a stripped motion photo: the JPEG still carries the XMP that announces a
    /// video ("MotionPhoto=1", Item:Length) but the trailing video was dropped by an export
    /// or re-save, so the declared offset lands inside the JPEG's own pixel data.
    /// </summary>
    [Fact]
    public async Task MetadataWithoutVideo_IsNotPlayable()
    {
        var directory = MotionPhotoFixtures.CreateTempDirectory();
        try
        {
            var file = MotionPhotoFixtures.CreateEmbeddedMotionPhoto(directory, "stripped.jpg",
                [], MotionPhotoFixtures.NewStandardXmp(500));

            var info = MotionPhotoDetector.TryDetect(file, null);
            Assert.NotNull(info);
            Assert.Equal(MotionPhotoSource.EmbeddedXmp, info!.Source);

            Assert.False(await MotionPhotoExtractor.HasPlayableVideoAsync(file, info,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            MotionPhotoFixtures.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task EmbeddedVideo_IsPlayable()
    {
        var directory = MotionPhotoFixtures.CreateTempDirectory();
        try
        {
            var video = await File.ReadAllBytesAsync(MotionPhotoFixtures.SampleVideoPath,
                TestContext.Current.CancellationToken);
            var file = MotionPhotoFixtures.CreateEmbeddedMotionPhoto(directory, "with-video.jpg",
                video, MotionPhotoFixtures.NewStandardXmp(video.Length));

            var info = MotionPhotoDetector.TryDetect(file, null);
            Assert.NotNull(info);

            Assert.True(await MotionPhotoExtractor.HasPlayableVideoAsync(file, info!,
                TestContext.Current.CancellationToken));
        }
        finally
        {
            MotionPhotoFixtures.DeleteDirectory(directory);
        }
    }
}
