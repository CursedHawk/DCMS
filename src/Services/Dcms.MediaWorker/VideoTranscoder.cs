using System.Globalization;
using System.Text;
using FFMpegCore;
using FFMpegCore.Enums;

namespace Dcms.MediaWorker;

/// <summary>One quality of a video, as the playlist announces it.</summary>
public sealed record Rendition(int Width, int Height, int Bandwidth);

public sealed record HlsFile(string Name, string LocalPath, string ContentType);

public sealed record VideoTranscodeResult(
    IReadOnlyList<HlsFile> HlsFiles,    // everything under the hls/ prefix (playlists + segments)
    IReadOnlyList<int> Renditions,      // heights produced (for variant records)
    string PosterPath);

/// <summary>
/// Produces an HLS ladder (the source's own height up to 1080, then 720 and 480 below it) with
/// 6-second H.264/AAC segments, a hand-written master playlist, and a poster
/// frame. Each rendition is a separate ffmpeg pass for predictable output.
/// </summary>
public sealed class VideoTranscoder
{
    private static readonly (int Height, int Bandwidth)[] Ladder =
    [
        (1080, 5_000_000),
        (720, 2_800_000),
        (480, 1_400_000),
    ];

    /// <param name="progress">0 to 1 across every rendition, from ffmpeg's own clock.</param>
    public async Task<VideoTranscodeResult> TranscodeAsync(
        string inputFile, string workDir, CancellationToken ct, Action<double>? progress = null)
    {
        var hlsDir = Path.Combine(workDir, "hls");
        Directory.CreateDirectory(hlsDir);

        var probe = await FFProbe.AnalyseAsync(inputFile, cancellationToken: ct);
        var video = probe.PrimaryVideoStream;
        var (width, height) = (video?.Width ?? 1920, video?.Height ?? 1080);
        if (video is not null && video.Rotation % 180 != 0) (width, height) = (height, width); // a phone held upright

        // Decided up front so progress has a denominator.
        var planned = Plan(width, height);
        for (var i = 0; i < planned.Count; i++)
        {
            var done = i;
            await TranscodeRenditionAsync(inputFile, hlsDir, planned[i].Height, probe.Duration,
                percent => progress?.Invoke((done + Math.Clamp(percent, 0, 100) / 100.0) / planned.Count), ct);
        }

        WriteMasterPlaylist(hlsDir, planned);

        // A second in, or halfway through a clip that is over by then.
        var poster = Path.Combine(workDir, "poster.jpg");
        var at = TimeSpan.FromSeconds(Math.Min(1, probe.Duration.TotalSeconds / 2));
        await FFMpeg.SnapshotAsync(inputFile, poster, captureTime: at, cancellationToken: ct);

        var files = Directory.GetFiles(hlsDir)
            .Select(p => new HlsFile(Path.GetFileName(p), p, ContentTypeFor(p)))
            .ToList();

        return new VideoTranscodeResult(files, planned.Select(r => r.Height).ToList(), poster);
    }

    /// <summary>What to make of a source this size: never larger than it, never the same size twice.
    /// Sizes are even, which H.264 requires.</summary>
    public static IReadOnlyList<Rendition> Plan(int width, int height)
    {
        var top = Math.Max(2, Math.Min(Ladder[0].Height, height) / 2 * 2);
        return Ladder.Select(l => l.Height).Where(h => h < top).Prepend(top)
            .Select(h => new Rendition(
                Math.Max(2, (int)Math.Round((double)width * h / height / 2) * 2), h,
                Ladder.Last(l => l.Height >= h || l == Ladder[0]).Bandwidth))
            .ToList();
    }

    private static async Task TranscodeRenditionAsync(
        string input, string hlsDir, int height, TimeSpan duration, Action<double> percent, CancellationToken ct)
    {
        var playlist = Path.Combine(hlsDir, $"r{height}.m3u8");
        var segmentPattern = Path.Combine(hlsDir, $"r{height}_%03d.ts");

        await FFMpegArguments
            .FromFileInput(input)
            .OutputToFile(playlist, overwrite: true, options => options
                .WithVideoCodec("libx264")
                .WithConstantRateFactor(21)
                .WithAudioCodec("aac")
                .WithAudioBitrate(128)
                .WithCustomArgument($"-vf scale=-2:{height}")
                .WithCustomArgument("-pix_fmt yuv420p") // browsers play no other H.264, and phones record HDR
                .WithCustomArgument("-hls_time 6")
                .WithCustomArgument("-hls_playlist_type vod")
                .WithCustomArgument($"-hls_segment_filename \"{segmentPattern}\"")
                .ForceFormat("hls"))
            .NotifyOnProgress(percent, duration)
            .CancellableThrough(ct)
            .ProcessAsynchronously();
    }

    private static void WriteMasterPlaylist(string hlsDir, IReadOnlyList<Rendition> renditions)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");
        foreach (var (width, height, bandwidth) in renditions)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},RESOLUTION={width}x{height}"));
            sb.AppendLine($"r{height}.m3u8");
        }
        File.WriteAllText(Path.Combine(hlsDir, "master.m3u8"), sb.ToString());
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path) switch
    {
        ".m3u8" => "application/vnd.apple.mpegurl",
        ".ts" => "video/mp2t",
        _ => "application/octet-stream",
    };
}
