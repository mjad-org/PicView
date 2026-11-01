using PicView.Avalonia.MotionPhoto;
using PicView.Core.MotionPhoto;

namespace PicView.Tests.MotionPhoto;

/// <summary>
/// Reports, per file, which stage of the motion photo pipeline succeeds: detection (and
/// where it thinks the video starts), extraction (and how many bytes it produced), and
/// decoding (and whether a frame comes out). Point it at a file or a folder:
/// <code>PV_MOTION_PHOTOS=~/Pictures/samsung dotnet test --filter-method "*Diagnose*"</code>
/// Skipped when the variable is not set, so it never runs in a normal test pass.
/// </summary>
public class MotionPhotoDiagnosticTests
{
    [Fact]
    public void DiagnoseEveryFileInTheGivenPath()
    {
        var target = Environment.GetEnvironmentVariable("PV_MOTION_PHOTOS");
        if (string.IsNullOrWhiteSpace(target))
        {
            Assert.Skip("set PV_MOTION_PHOTOS to a file or folder to run the diagnostic");
        }

        var path = target!.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var files = Directory.Exists(path)
            ? Directory.EnumerateFiles(path)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".jpg" or ".jpeg" or ".heic" or ".heif" or ".livp")
                .OrderBy(f => f)
                .ToArray()
            : [path];

        if (files.Length is 0)
        {
            Assert.Skip($"no images found in {path}");
        }

        foreach (var file in files)
        {
            Diagnose(file);
        }
    }

    private static void Diagnose(string path)
    {
        var fileInfo = new FileInfo(path);
        Console.WriteLine($"=== {fileInfo.Name}  ({fileInfo.Length:N0} bytes)");

        var info = MotionPhotoDetector.TryDetect(fileInfo, null);
        if (info is null)
        {
            Console.WriteLine("  detect : NO  (not treated as a motion photo, no badge)");
            return;
        }

        Console.WriteLine($"  detect : {info.Source}  offset={info.VideoOffset:N0}  length={info.VideoLength:N0}  sidecar={info.SidecarFile?.Name ?? "-"}");
        Console.WriteLine($"  bytes  : {DescribeAt(fileInfo, info.VideoOffset)}");

        Stream? stream;
        try
        {
            stream = MotionPhotoExtractor.ExtractAsync(fileInfo, info, TestContext.Current.CancellationToken)
                .AsTask().GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Console.WriteLine($"  extract: THREW {e.GetType().Name}: {e.Message}");
            return;
        }

        if (stream is null)
        {
            Console.WriteLine("  extract: FAILED  (no stream -> nothing to play)");
            return;
        }

        using (stream)
        {
            Console.WriteLine($"  extract: ok, {stream.Length:N0} bytes");
            using var decoder = MotionPhotoDecoder.Create(stream);
            if (decoder is null)
            {
                Console.WriteLine("  decode : FAILED  (demuxer/codec could not open the stream)");
                return;
            }

            Console.WriteLine($"  decode : ok {decoder.Width}x{decoder.Height} duration={decoder.Duration:0.000}s");

            using var firstFrame = new ManualResetEventSlim(false);
            var bytes = 0;
            decoder.FrameReady += (index, _, byteCount, _, _) =>
            {
                bytes = byteCount;
                firstFrame.Set();
                decoder.ReleaseBuffer(index);
            };
            decoder.Ended += (_, _) => firstFrame.Set();
            decoder.Play();
            firstFrame.Wait(TimeSpan.FromSeconds(10));
            Console.WriteLine(bytes > 0
                ? $"  frames : ok, first frame {bytes:N0} bytes"
                : "  frames : NONE  (opened, but produced no picture)");
        }
    }

    /// <summary>Hex of the first bytes at a position, to tell ftyp boxes from SEF/trailer data.</summary>
    private static string DescribeAt(FileInfo fileInfo, long offset)
    {
        if (offset <= 0 || offset >= fileInfo.Length)
        {
            return $"(offset {offset} outside the file)";
        }

        using var stream = File.OpenRead(fileInfo.FullName);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[16];
        var read = stream.Read(buffer, 0, buffer.Length);
        var hex = Convert.ToHexString(buffer.AsSpan(0, read));
        var ascii = new string(buffer.AsSpan(0, read).ToArray().Select(b => b is >= 32 and < 127 ? (char)b : '.').ToArray());
        return $"@{offset} {hex}  '{ascii}'";
    }
}
