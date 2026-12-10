using System.Security.Cryptography;
using Dcms.Shared.Storage;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Solution package files in the solutions bucket (ADR 0045 part 2): each workspace's version files
/// and import uploads under <c>tenants/{tenantId}/</c>, the platform catalogue under <c>catalog/</c>.
/// A package is uploaded once and read by the jobs that plan and import it; a version is packaged
/// once and downloaded from here.
/// </summary>
public sealed class SolutionFiles(IObjectStorage storage, IOptions<StorageOptions> options)
{
    /// <summary>How long an upload waits for its import.</summary>
    public static readonly TimeSpan UploadLifetime = TimeSpan.FromHours(24);

    public string Bucket => options.Value.SolutionsBucket;

    public static string TenantPrefix(Guid tenantId) => $"tenants/{tenantId}/";

    public static string UploadKey(Guid tenantId, Guid uploadId) => $"{TenantPrefix(tenantId)}uploads/{uploadId}.zip";

    public static string VersionKey(Guid tenantId, Guid solutionId, string version) => $"{TenantPrefix(tenantId)}versions/{solutionId}/{version}.zip";

    /// <summary>Keeps an uploaded package for <see cref="UploadLifetime"/>; its id (a v7 Guid) says when it came.</summary>
    public async Task<Guid> PutUploadAsync(Guid tenantId, Stream upload, long length, CancellationToken ct)
    {
        if (length > SolutionPackages.MaxBytes) throw new EnvironmentMigrationException("environments.errors.notAPackage", "too large");
        var id = Guid.CreateVersion7();
        await storage.PutAsync(Bucket, UploadKey(tenantId, id), upload, length, "application/zip", ct);
        return id;
    }

    /// <summary>A local package file stored under <paramref name="key"/>: its size and SHA-256.</summary>
    public async Task<(long Size, string Sha256)> PutFileAsync(string key, string path, CancellationToken ct)
    {
        string sha;
        await using (var read = File.OpenRead(path)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, ct));
        await using var file = File.OpenRead(path);
        await storage.PutAsync(Bucket, key, file, file.Length, "application/zip", ct);
        return (file.Length, sha);
    }

    /// <summary>The object as a temporary file, deleted when the stream is closed; null when there is none.</summary>
    public async Task<Stream?> OpenAsync(string key, CancellationToken ct)
    {
        if (!await storage.ExistsAsync(Bucket, key, ct)) return null;
        var path = Path.Combine(Path.GetTempPath(), $"dcms-solution-{Guid.NewGuid():N}.zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await storage.GetToAsync(Bucket, key, file, ct: ct);
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct) => storage.DeleteAsync(Bucket, key, ct);

    /// <summary>Uploads older than <see cref="UploadLifetime"/>, every workspace's: how many went.</summary>
    public async Task<int> SweepUploadsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var gone = 0;
        var stale = new List<string>();
        await foreach (var key in storage.ListKeysAsync(Bucket, "tenants/", ct))
        {
            if (key.Split('/') is [_, _, "uploads", var file] && Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)
                && now - CreatedAt(id) > UploadLifetime)
            {
                stale.Add(key);
            }
        }
        foreach (var key in stale)
        {
            await storage.DeleteAsync(Bucket, key, ct);
            gone++;
        }
        return gone;
    }

    /// <summary>When a v7 Guid was made: its first 48 bits are Unix milliseconds.</summary>
    internal static DateTimeOffset CreatedAt(Guid v7)
    {
        Span<byte> bytes = stackalloc byte[16];
        v7.TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = 0;
        for (var i = 0; i < 6; i++) ms = (ms << 8) | bytes[i];
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
