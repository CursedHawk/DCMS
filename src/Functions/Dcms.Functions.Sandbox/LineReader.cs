using System.Text;

namespace Dcms.Functions.Sandbox;

/// <summary>
/// UTF-8 lines from a stream, none kept past <c>max</c> characters: a longer one comes back cut,
/// one past the cap, so whoever reads it can tell it was too long.
/// </summary>
public sealed class LineReader(Stream stream, int max)
{
    private readonly StreamReader _reader = new(stream, Encoding.UTF8, false, 16 * 1024);
    private readonly char[] _buffer = new char[16 * 1024];
    private int _start;
    private int _end;

    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await _reader.ReadAsync(_buffer.AsMemory(), ct);
                if (_end == 0)
                {
                    return line.Length > 0 ? line.ToString() : null;
                }
            }
            var newline = Array.IndexOf(_buffer, '\n', _start, _end - _start);
            var stop = newline < 0 ? _end : newline;
            if (line.Length <= max)
            {
                line.Append(_buffer, _start, Math.Min(stop - _start, max + 1 - line.Length));
            }
            _start = newline < 0 ? _end : newline + 1;
            if (newline >= 0)
            {
                return line.ToString();
            }
        }
    }
}
