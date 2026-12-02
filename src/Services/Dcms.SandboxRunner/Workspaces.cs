using System.Formats.Tar;
using System.Text;
using System.Text.RegularExpressions;
using Dcms.Shared.Contracts.Sandbox;

namespace Dcms.SandboxRunner;

/// <summary>Thrown for a workspace that does not exist (any more): the API answers 404.</summary>
public sealed class WorkspaceNotFoundException(string id) : Exception($"No sandbox workspace {id}.");

/// <summary>
/// What a sandbox backend does (SR5 seam, ADR 0040). Docker is the one implementation today; a
/// Kubernetes one maps a workspace to a PVC and a step to a Pod. Callers and the API stay as they are.
/// </summary>
public interface IWorkspaceBackend
{
    /// <summary>A fresh, empty workspace. A backend also sweeps what dead callers left behind.</summary>
    Task<SandboxWorkspace> CreateAsync(CancellationToken ct);

    /// <summary>Copies a tar into /work, re-written by <see cref="Workspaces.NormalizeTreeAsync"/>.</summary>
    Task PutTreeAsync(string id, Stream tar, CancellationToken ct);

    /// <summary>Runs one step to completion; its timeout is enforced by the backend.</summary>
    Task<SandboxRunResult> RunAsync(string id, SandboxRunRequest request, CancellationToken ct);

    /// <summary>Streams /work/dist as a tar into <paramref name="destination"/>; false when there is none.</summary>
    Task<bool> GetDistAsync(string id, Stream destination, CancellationToken ct);

    Task DeleteAsync(string id);
}

/// <summary>The rules every backend applies, whatever runs the containers.</summary>
public static partial class Workspaces
{
    /// <summary>The sandbox image's `node` user. It owns every file it is given, so the build can
    /// rewrite any of them (yarn 1 rewrites an out-of-date yarn.lock in place).</summary>
    public const int SandboxUid = 1000;

    private const int MaxOutputChars = 1_000_000;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    public static bool IsId(string id) => IdPattern().IsMatch(id);

    public static async Task NormalizeTreeAsync(Stream input, Stream output, CancellationToken ct)
    {
        await using var reader = new TarReader(input, leaveOpen: true);
        await using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var isDir = entry.EntryType == TarEntryType.Directory;
            if (!isDir && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }
            var name = entry.Name;
            var segments = name.TrimEnd('/').Split('/');
            if (name.StartsWith('/') || name.Contains('\\') || name.Contains('\0')
                || segments.Any(s => s == ".." || (s.Length == 0 && name != "./")))
            {
                throw new InvalidDataException($"The tree holds a path outside /work: {name}");
            }
            var copy = new PaxTarEntry(isDir ? TarEntryType.Directory : TarEntryType.RegularFile, name)
            {
                Uid = SandboxUid,
                Gid = SandboxUid,
                Mode = isDir ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100,
            };
            if (!isDir)
            {
                copy.DataStream = entry.DataStream;
            }
            await writer.WriteEntryAsync(copy, ct);
        }
    }

    public static string Tail(string s) => s.Length <= MaxOutputChars ? s : "…" + s[^MaxOutputChars..];

    /// <summary>Reads a stream to its end, keeping only the last <see cref="MaxOutputChars"/>.</summary>
    public static async Task<string> ReadTailAsync(TextReader reader, CancellationToken ct)
    {
        var tail = new StringBuilder();
        var buffer = new char[16 * 1024];
        var dropped = false;
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > 2 * MaxOutputChars)
            {
                tail.Remove(0, tail.Length - MaxOutputChars);
                dropped = true;
            }
        }
        var text = Tail(tail.ToString());
        return dropped && !text.StartsWith('…') ? "…" + text : text;
    }
}
