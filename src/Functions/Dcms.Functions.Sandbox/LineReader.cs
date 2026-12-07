using System.Text;

namespace Dcms.Functions.Sandbox;

/// <summary>
/// UTF-8 lines from a stream, none kept past <c>max</c> bytes: a longer one comes back cut, one
/// past the cap, so whoever reads it can tell it was too long. Read as bytes, so that what follows
/// a line can be raw bytes too (<see cref="ReadBytesAsync"/>: a deployment's code, ADR 0041).
/// </summary>
public sealed class LineReader(Stream stream, int max)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await stream.ReadAsync(_buffer, ct);
                if (_end == 0)
                {
                    return line.Length > 0 ? Decode(line) : null;
                }
            }
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var stop = newline < 0 ? _end : newline;
            if (line.Length <= max)
            {
                await line.WriteAsync(_buffer.AsMemory(_start, (int)Math.Min(stop - _start, max + 1 - line.Length)), ct);
            }
            _start = newline < 0 ? _end : newline + 1;
            if (newline >= 0)
            {
                return Decode(line);
            }
        }
    }

    /// <summary>Exactly <paramref name="count"/> bytes, or null when the stream ends first.</summary>
    public async Task<byte[]?> ReadBytesAsync(int count, CancellationToken ct)
    {
        var bytes = new byte[count];
        var filled = Math.Min(count, _end - _start);
        Array.Copy(_buffer, _start, bytes, 0, filled);
        _start += filled;
        while (filled < count)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(filled), ct);
            if (read == 0) return null;
            filled += read;
        }
        return bytes;
    }

    private static string Decode(MemoryStream line) => Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
}
