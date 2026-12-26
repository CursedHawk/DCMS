extern alias MediaWorkerApp;

using MediaWorkerApp::Dcms.MediaWorker;

namespace Dcms.IntegrationTests.Media;

/// <summary>
/// The waveform for the audio player. A full-scale negative sample (-32768) used to throw on
/// Math.Abs(short) and fail the whole import of any loudly mastered WAV (2026-10-06).
/// </summary>
public class AudioPeaksTests
{
    [Fact]
    public async Task A_full_scale_negative_sample_is_a_full_peak()
    {
        var pcm = new byte[4];
        BitConverter.TryWriteBytes(pcm.AsSpan(0, 2), short.MinValue);
        BitConverter.TryWriteBytes(pcm.AsSpan(2, 2), (short)16384);

        var peaks = await AudioTranscoder.PeaksOfAsync(new MemoryStream(pcm), TestContext.Current.CancellationToken);

        peaks.Max().Should().Be(1f);
        peaks.Should().OnlyContain(p => p >= 0f && p <= 1f);
    }

    [Fact]
    public async Task No_samples_is_no_waveform() =>
        (await AudioTranscoder.PeaksOfAsync(new MemoryStream(), TestContext.Current.CancellationToken)).Should().BeEmpty();

    /// <summary>However long the sound, and however the pipe cuts it up, each peak lands where it was heard.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(25_600)]
    [InlineData(25_601)]
    [InlineData(3_000_000)]
    public async Task A_peak_lands_where_it_was_heard(int samples)
    {
        var pcm = new byte[samples * 2 + 1]; // a stray last byte is no sample
        foreach (var (at, level) in new[] { (0.0, 8192), (0.501, 16384), (0.999999, -32768) })
        {
            BitConverter.TryWriteBytes(pcm.AsSpan((int)(samples * at) * 2, 2), (short)level);
        }

        var peaks = await AudioTranscoder.PeaksOfAsync(new Drip(pcm), TestContext.Current.CancellationToken);

        peaks.Should().HaveCount(400);
        peaks[0].Should().Be(0.25f);
        peaks[200].Should().Be(0.5f);
        peaks[399].Should().Be(1f);
        peaks.Count(p => p > 0).Should().Be(3);
    }

    /// <summary>A pipe that hands over an odd number of bytes at a time.</summary>
    private sealed class Drip(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 4097)], cancellationToken);
    }
}
