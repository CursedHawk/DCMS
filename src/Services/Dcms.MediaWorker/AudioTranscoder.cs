using System.Text.Json;
using FFMpegCore;
using FFMpegCore.Pipes;

namespace Dcms.MediaWorker;

public sealed record AudioTranscodeResult(string AacPath, byte[] PeaksJson, TimeSpan Duration);

/// <summary>
/// Normalizes audio to AAC (m4a) and produces a coarse waveform-peaks JSON for
/// the player UI (downsampled absolute amplitudes from a mono PCM decode).
/// </summary>
public sealed class AudioTranscoder
{
    private const int PeakBuckets = 400;

    /// <param name="progress">0 to 1 through the encode, from ffmpeg's own clock.</param>
    public async Task<AudioTranscodeResult> TranscodeAsync(
        string inputFile, string workDir, CancellationToken ct, Action<double>? progress = null)
    {
        var probe = await FFProbe.AnalyseAsync(inputFile, cancellationToken: ct);
        var duration = probe.Duration;

        var aac = Path.Combine(workDir, "audio.m4a");
        await FFMpegArguments
            .FromFileInput(inputFile)
            .OutputToFile(aac, overwrite: true, options => options
                .WithAudioCodec("aac")
                .WithAudioBitrate(192)
                .WithCustomArgument("-vn"))
            .NotifyOnProgress(percent => progress?.Invoke(Math.Clamp(percent, 0, 100) / 100.0), duration)
            .CancellableThrough(ct)
            .ProcessAsynchronously();

        var peaks = await ComputePeaksAsync(inputFile, ct);
        var json = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, buckets = PeakBuckets, peaks });
        return new AudioTranscodeResult(aac, json, duration);
    }

    // Decode to mono 8kHz PCM s16le and downsample to PeakBuckets max-amplitude buckets.
    private static async Task<float[]> ComputePeaksAsync(string inputFile, CancellationToken ct)
    {
        float[] peaks = [];
        await FFMpegArguments
            .FromFileInput(inputFile)
            .OutputToPipe(new StreamPipeSink(async (pcm, token) => peaks = await PeaksOfAsync(pcm, token)), options => options
                .WithAudioCodec("pcm_s16le")
                .WithCustomArgument("-ac 1")
                .WithCustomArgument("-ar 8000")
                .ForceFormat("s16le"))
            .CancellableThrough(ct)
            .ProcessAsynchronously();

        return peaks;
    }

    /// <summary>
    /// Max amplitude per bucket, 0–1, from mono s16le PCM.
    ///
    /// <para>Widened to int before <see cref="Math.Abs(int)"/>: a full-scale negative sample is
    /// -32768, which has no positive short, so <c>Math.Abs(short)</c> throws "Negating the minimum
    /// value of a twos complement number is invalid" — and any loudly mastered track has one. That
    /// failed whole WAV imports (2026-10-06).</para>
    ///
    /// <para>Read as it streams, in memory that does not grow with the length: an hour of sound is
    /// 58 MB decoded, and a 1 GB upload can hold many. How long it is shows only at the end, so peaks are
    /// kept per window, and each time the windows run out every two become one.</para>
    /// </summary>
    public static async Task<float[]> PeaksOfAsync(Stream pcm, CancellationToken ct)
    {
        var windows = new float[PeakBuckets * 64];
        var perWindow = 1L;
        var samples = 0L;
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await pcm.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)) > 1)
        {
            for (var i = 0; i + 1 < read; i += 2, samples++)
            {
                if (samples / perWindow == windows.Length)
                {
                    for (var w = 0; w < windows.Length / 2; w++) windows[w] = Math.Max(windows[2 * w], windows[2 * w + 1]);
                    Array.Clear(windows, windows.Length / 2, windows.Length / 2);
                    perWindow *= 2;
                }
                var sample = Math.Abs((int)BitConverter.ToInt16(buffer, i)) / 32768f;
                ref var peak = ref windows[samples / perWindow];
                if (sample > peak) peak = sample;
            }
        }
        if (samples == 0)
        {
            return [];
        }

        var peaks = new float[PeakBuckets];
        var used = (samples + perWindow - 1) / perWindow;
        for (var w = 0L; w < used; w++)
        {
            var bucket = used < PeakBuckets ? w : w * PeakBuckets / used;
            peaks[bucket] = Math.Max(peaks[bucket], windows[w]);
        }
        return peaks;
    }
}
