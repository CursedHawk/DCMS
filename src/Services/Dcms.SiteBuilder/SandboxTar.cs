using System.Formats.Tar;

namespace Dcms.SiteBuilder;

/// <summary>
/// The work tree goes to sandbox-runner as a tar stream and dist/ comes back as one, so the
/// sandbox shares no host path with this service (SR2, #682). The runner re-writes what it is
/// given (ownership, modes, plain files only); this side reads back only plain files.
/// </summary>
public static class SandboxTar
{
    /// <summary>The sandbox image's <c>node</c> user. It owns every entry, so the build can rewrite
    /// any file it was given (yarn 1 rewrites an out-of-date yarn.lock in place).</summary>
    public const int SandboxUid = 1000;

    private const UnixFileMode DirMode = (UnixFileMode)0b111_101_101;
    private const UnixFileMode FileMode = (UnixFileMode)0b110_100_100;

    /// <summary>The most a build may hand back: it is copied to this service's disk, then kept in storage.</summary>
    public const long MaxDistBytes = 1L << 30;
    public const int MaxDistFiles = 20_000;

    public static async Task WriteAsync(string root, Stream output, CancellationToken ct)
    {
        await using var tar = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        await tar.WriteEntryAsync(Entry(TarEntryType.Directory, "./", DirMode), ct);
        // A directory is always listed before anything inside it.
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (Directory.Exists(path))
            {
                await tar.WriteEntryAsync(Entry(TarEntryType.Directory, name + "/", DirMode), ct);
                continue;
            }
            await using var data = File.OpenRead(path);
            var entry = Entry(TarEntryType.RegularFile, name, FileMode);
            entry.DataStream = data;
            await tar.WriteEntryAsync(entry, ct);
        }
    }

    /// <summary>
    /// Writes the regular files of a <c>docker cp &lt;dir&gt; -</c> stream under
    /// <paramref name="destination"/>, without the stream's top folder. What the build left there
    /// is untrusted: links, devices and any path that would leave the destination are skipped.
    /// </summary>
    public static async Task<int> ExtractFilesAsync(Stream input, string destination, CancellationToken ct, long maxBytes = MaxDistBytes)
    {
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var written = 0;
        var bytes = 0L;
        await using var tar = new TarReader(input, leaveOpen: true);
        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var slash = entry.Name.IndexOf('/');
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || entry.DataStream is null || slash < 0)
            {
                continue;
            }
            var target = Path.GetFullPath(Path.Combine(root, entry.Name[(slash + 1)..]));
            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                continue;
            }
            if ((bytes += entry.Length) > maxBytes || written >= MaxDistFiles)
            {
                throw new InvalidOperationException(
                    $"The built site is too large: dist/ may hold at most {maxBytes >> 20} MB in {MaxDistFiles} files.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var file = File.Create(target);
            await entry.DataStream.CopyToAsync(file, ct);
            written++;
        }
        return written;
    }

    private static PaxTarEntry Entry(TarEntryType type, string name, UnixFileMode mode) =>
        new(type, name) { Uid = SandboxUid, Gid = SandboxUid, Mode = mode };
}
