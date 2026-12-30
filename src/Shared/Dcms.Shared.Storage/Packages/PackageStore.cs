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
    public const int MaxPackageBytes = 50 * 1024 * 1024;
    private const long MaxUnpackedBytes = 400L * 1024 * 1024;
    private const int MaxEntries = 100_000;
    private const int MaxRecordBytes = 64 * 1024;
    private const int MaxPathChars = 512;

    /// <summary>The archive's bytes, which are what <paramref name="integrity"/> says, or an exception saying why not.</summary>
    public async Task<byte[]> GetAsync(string url, string integrity, CancellationToken ct)
    {
        var key = Integrity.Key(integrity);
        try
        {
            await using var cached = await storage.OpenReadAsync(Bucket, key, ct: ct);
            if (cached is not null)
            {
                var bytes = await ReadBoundedAsync(cached.Body, cached.Size, ct);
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
        var fetched = await ReadBoundedAsync(body, response.Content.Headers.ContentLength, ct);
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
        var bytes = await ReadBoundedAsync(body, response.Content.Headers.ContentLength, ct);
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
            using var reader = new StreamReader(entry.DataStream ?? Stream.Null, leaveOpen: true);
            files[path] = await reader.ReadToEndAsync(ct);
        }
        return files;
    }

    /// <summary>One archive's files, by path in the package. An entry is readable until the next is asked for; leave its stream open.</summary>
    public static async IAsyncEnumerable<(string Path, TarEntry Entry)> EntriesAsync(byte[] tgz, [EnumeratorCancellation] CancellationToken ct)
    {
        var entries = 0;
        await using var unpacked = new Bounded(new GZipStream(new MemoryStream(tgz, writable: false), CompressionMode.Decompress));
        await using var tar = new TarReader(unpacked);
        while (true)
        {
            unpacked.AtHeader = true;
            var entry = await tar.GetNextEntryAsync(copyData: false, ct);
            unpacked.AtHeader = false;
            if (entry is null) yield break;
            if (++entries > MaxEntries) throw new PackageException($"A package has at most {MaxEntries} files.");
            if (entry.Name.Length > MaxPathChars) throw TooLong();
            var name = entry.Name.Replace('\\', '/');
            var relative = name[(name.IndexOf('/') + 1)..];
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && relative.Length < name.Length && !relative.Contains("..", StringComparison.Ordinal))
            {
                yield return (relative, entry);
            }
            // To its end here, so that what the tar reader reads by itself is headers and records only.
            if (entry.DataStream is { } rest) await rest.CopyToAsync(Stream.Null, ct);
        }
    }

    private static PackageException TooLong() => new("This package's archive has a file name or attribute too long to be one.");

    /// <summary>
    /// Everything that comes out of the archive counts, also what the tar reader skips or keeps to
    /// itself (long names, attributes): an entry's own length says nothing about those.
    /// </summary>
    private sealed class Bounded(Stream inner) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        private const int Header = 512;
        private bool _recordNext;

        /// <summary>While the tar reader looks for the next entry: whatever it reads is a header or a record.</summary>
        public bool AtHeader { get; set; }

        // The tar reader sets memory aside for a long name or an attribute record by what its header
        // says, and checks nothing else in the header, the checksum included: neither is anything here.
        private void Refuse(ReadOnlySpan<byte> block)
        {
            var record = _recordNext;
            _recordNext = false;
            if (record || block.Length != Header || !"LKxg"u8.Contains(block[156])) return;
            long size = 0;
            foreach (var digit in block[124..136].TrimEnd(" \0"u8).TrimStart((byte)' '))
            {
                // Tar's other way of writing a number is for sizes no record has.
                if (digit is < (byte)'0' or > (byte)'7') throw TooLong();
                size = size * 8 + (digit - '0');
            }
            if (size > MaxRecordBytes) throw TooLong();
            _recordNext = size == Header; // The one record that is as long as a header.
        }

        private int Count(int read) => (_read += read) <= MaxUnpackedBytes
            ? read
            : throw new PackageException($"A package unpacks to at most {MaxUnpackedBytes / (1024 * 1024)} MB.");

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (!AtHeader) return Count(inner.Read(buffer));
            if (buffer.Length > MaxRecordBytes) throw TooLong();
            // Whole, so that a header is seen as one.
            var read = Count(inner.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
            Refuse(buffer[..read]);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!AtHeader) return Count(await inner.ReadAsync(buffer, cancellationToken));
            if (buffer.Length > MaxRecordBytes) throw TooLong();
            var read = Count(await inner.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken));
            Refuse(buffer.Span[..read]);
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <param name="size">What the sender says it is: held once at that size, not grown and copied, as several are read at a time.</param>
    private static async Task<byte[]> ReadBoundedAsync(Stream stream, long? size, CancellationToken ct)
    {
        using var buffer = new MemoryStream((int)Math.Clamp(size ?? 0, 0, MaxPackageBytes));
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
        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }
}

/// <summary>A package that cannot be installed, and why: a build problem, not a server error.</summary>
public sealed class PackageException(string message) : Exception(message);
