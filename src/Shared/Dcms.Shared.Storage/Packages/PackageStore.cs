using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Dcms.Shared.Storage.Packages;

/// <summary>
/// Package archives for builds (ADR 0031): fetched once from the public registry by their exact
/// URL, checked against their integrity before anything else, and kept by that hash. Public
/// packages are the same bytes for every tenant, so they are shared. Nothing is extracted or run
/// here: script-runner only unpacks them, offline, into the build.
/// </summary>
public sealed class PackageStore(IHttpClientFactory http, IObjectStorage storage, ILogger<PackageStore> logger)
{
    public const string HttpClientName = "functions-packages";
    public const string Bucket = "dcms-packages";
    public const int MaxPackageBytes = 25 * 1024 * 1024;
    private const long MaxUnpackedBytes = 400L * 1024 * 1024;

    /// <summary>The archive's bytes, which are what <paramref name="integrity"/> says, or an exception saying why not.</summary>
    public async Task<byte[]> GetAsync(string url, string integrity, CancellationToken ct)
    {
        var key = Integrity.Key(integrity);
        try
        {
            if (await storage.ExistsAsync(Bucket, key, ct))
            {
                await using var cached = await storage.GetAsync(Bucket, key, ct);
                var bytes = await ReadBoundedAsync(cached, ct);
                if (Integrity.Matches(integrity, bytes)) return bytes;
                logger.LogWarning("Cached package {Key} does not match its integrity; fetching it again.", key);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The cache is a cache: without it a build fetches from the registry.
            logger.LogWarning(e, "Could not read cached package {Key}.", key);
        }

        using var response = await http.CreateClient(HttpClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new PackageException($"{url} answered {(int)response.StatusCode}.");
        }
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var fetched = await ReadBoundedAsync(body, ct);
        if (!Integrity.Matches(integrity, fetched))
        {
            throw new PackageException($"{url} is not what the lockfile's integrity says: refused.");
        }
        try
        {
            using var copy = new MemoryStream(fetched, writable: false);
            await storage.PutAsync(Bucket, key, copy, fetched.Length, "application/octet-stream", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not cache package {Key}.", key);
        }
        return fetched;
    }

    /// <summary>
    /// An archive no lock vouches for yet, for the resolver to hash into one (ADR 0031): fetched
    /// from the registry, and cached under the hash it turns out to have.
    /// </summary>
    public async Task<byte[]> GetUncheckedAsync(string url, CancellationToken ct)
    {
        using var response = await http.CreateClient(HttpClientName).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new PackageException($"{url} answered {(int)response.StatusCode}.");
        }
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var bytes = await ReadBoundedAsync(body, ct);
        try
        {
            var key = Integrity.Key("sha512-" + Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(bytes)));
            using var copy = new MemoryStream(bytes, writable: false);
            await storage.PutAsync(Bucket, key, copy, bytes.Length, "application/octet-stream", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not cache {Url}.", url);
        }
        return bytes;
    }

    public const long MaxTypesBytes = 12L * 1024 * 1024;

    /// <summary>
    /// The packages' type declarations and package.json files by install path, for an editor. In the
    /// order given until <see cref="MaxTypesBytes"/>, so put what matters first; the packages that
    /// could not be read or did not fit are <c>Missing</c>.
    /// </summary>
    public async Task<(Dictionary<string, string> Files, List<string> Missing)> TypesAsync(IReadOnlyList<LockedPackage> packages, CancellationToken ct)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        long total = 0;
        // A few at a time, in order: what a lock names is the caller's say, and all of it at once
        // could be gigabytes unpacked.
        foreach (var batch in packages.Chunk(6))
        {
            if (total >= MaxTypesBytes)
            {
                missing.AddRange(batch.Select(p => p.Name));
                continue;
            }
            var read = await Task.WhenAll(batch.Select(async package =>
            {
                try
                {
                    return await DeclarationsAsync(await GetAsync(package.Resolved, package.Integrity, ct), ct);
                }
                catch (Exception e) when (e is PackageException or HttpRequestException or InvalidDataException or EndOfStreamException)
                {
                    logger.LogDebug(e, "No declarations from {Package}.", package.Name);
                    return null;
                }
            }));
            foreach (var (package, files) in batch.Zip(read))
            {
                var size = files?.Sum(f => (long)f.Value.Length) ?? 0;
                if (files is null || total + size > MaxTypesBytes)
                {
                    missing.Add(package.Name);
                    continue;
                }
                total += size;
                foreach (var (path, text) in files) types[$"{package.Path}/{path}"] = text;
            }
        }
        return (types, missing);
    }

    /// <summary>One archive's declarations, by path in the package; null when they alone are over the limit.</summary>
    private static async Task<Dictionary<string, string>?> DeclarationsAsync(byte[] tgz, CancellationToken ct)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        await foreach (var (path, entry) in EntriesAsync(tgz, ct))
        {
            if (!(path == "package.json" || path.EndsWith(".d.ts", StringComparison.Ordinal)
                  || path.EndsWith(".d.mts", StringComparison.Ordinal) || path.EndsWith(".d.cts", StringComparison.Ordinal))) continue;
            if ((total += entry.Length) > MaxTypesBytes) return null;
            using var reader = new StreamReader(entry.DataStream ?? Stream.Null);
            files[path] = await reader.ReadToEndAsync(ct);
        }
        return files;
    }

    /// <summary>One archive's files, by path in the package. An entry is readable until the next is asked for.</summary>
    internal static async IAsyncEnumerable<(string Path, TarEntry Entry)> EntriesAsync(byte[] tgz, [EnumeratorCancellation] CancellationToken ct)
    {
        long total = 0;
        await using var gzip = new GZipStream(new MemoryStream(tgz, writable: false), CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            // Skipping an entry unpacks it all the same.
            if ((total += entry.Length) > MaxUnpackedBytes) throw new PackageException($"A package unpacks to at most {MaxUnpackedBytes / (1024 * 1024)} MB.");
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            var name = entry.Name.Replace('\\', '/');
            var slash = name.IndexOf('/');
            if (slash < 0) continue;
            var relative = name[(slash + 1)..];
            if (!relative.Contains("..", StringComparison.Ordinal)) yield return (relative, entry);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxPackageBytes)
            {
                throw new PackageException($"A package is at most {MaxPackageBytes / (1024 * 1024)} MB.");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}

/// <summary>A package that cannot be installed, and why: a build problem, not a server error.</summary>
public sealed class PackageException(string message) : Exception(message);
