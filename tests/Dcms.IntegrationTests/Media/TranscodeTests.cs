extern alias MediaWorkerApp;
using FFMpegCore;

namespace Dcms.IntegrationTests.Media;

/// <summary>
/// Exercises the real ffmpeg transcoder. Skipped unless ffmpeg/ffprobe are on
/// PATH. Generates a short synthetic clip, builds the HLS ladder, and checks the
/// playlists, segments and poster were produced.
/// </summary>
public class TranscodeTests
{
    [Theory]
    [InlineData(1920, 1080, "1920x1080 1280x720 854x480")]
    [InlineData(1280, 720, "1280x720 854x480")] // not 720 twice
    [InlineData(3840, 2160, "1920x1080 1280x720 854x480")]
    [InlineData(1080, 1920, "608x1080 404x720 270x480")] // a phone held upright
    [InlineData(640, 360, "640x360")]
    [InlineData(641, 361, "640x360")] // H.264 needs even sizes
    [InlineData(1, 1, "2x2")]
    public void The_ladder_is_never_larger_than_the_source_and_never_repeats(int width, int height, string expected)
        => string.Join(' ', MediaWorkerApp::Dcms.MediaWorker.VideoTranscoder.Plan(width, height).Select(r => $"{r.Width}x{r.Height}"))
            .Should().Be(expected);

    [FfmpegFact]
    public async Task Hls_ladder_produces_master_renditions_and_poster()
    {
        await TranscodeAsync("640x360", 3, "yuv420p");
        await TranscodeAsync("641x361", 3, "yuv444p"); // a screen recording
        await TranscodeAsync("640x360", 0.4, "yuv420p10le"); // a moment, in a phone's HDR
    }

    private static async Task TranscodeAsync(string size, double seconds, string pixels)
    {
        var ct = TestContext.Current.CancellationToken;
        var work = Path.Combine(Path.GetTempPath(), $"dcms-tx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        var input = Path.Combine(work, "input.mp4");

        try
        {
            // A test pattern.
            await FFMpegArguments
                .FromFileInput(FormattableString.Invariant($"testsrc=size={size}:rate=30:duration={seconds}"), verifyExists: false,
                    options => options.WithCustomArgument("-f lavfi"))
                .OutputToFile(input, overwrite: true, options => options
                    .WithVideoCodec("libx264")
                    .WithCustomArgument($"-pix_fmt {pixels}"))
                .ProcessAsynchronously();

            var transcoder = new MediaWorkerApp::Dcms.MediaWorker.VideoTranscoder();
            var result = await transcoder.TranscodeAsync(input, work, ct);

            var hlsDir = Path.Combine(work, "hls");
            File.Exists(Path.Combine(hlsDir, "master.m3u8")).Should().BeTrue();
            (await File.ReadAllTextAsync(Path.Combine(hlsDir, "master.m3u8"), ct)).Should().Contain("RESOLUTION=640x360");
            result.Renditions.Should().NotBeEmpty();
            var segment = Directory.GetFiles(hlsDir, "*.ts").Should().NotBeEmpty().And.Subject.First();
            (await FFProbe.AnalyseAsync(segment, cancellationToken: ct)).PrimaryVideoStream!.PixelFormat.Should().Be("yuv420p"); // all browsers play
            File.Exists(result.PosterPath).Should().BeTrue();
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }
    }
}
