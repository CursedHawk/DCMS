using System.Text.Json;
using System.Text.RegularExpressions;
using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Storage;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// The platform's solution catalogue (ADR 0045 S6): packages the platform console published,
/// which every workspace can install and upgrade from, and a new workspace can start with. Each
/// version is two objects, <c>{name}/{version}.zip</c> and its manifest <c>{name}/{version}.json</c>,
/// so listing reads no package.
/// </summary>
// shortcut: kept in the sites bucket under solution-catalog/, not a bucket of its own; give it one if it outgrows that.
public sealed partial class SolutionCatalog(IObjectStorage storage, IOptions<StorageOptions> options, SolutionPackages packages)
{
    private const string Prefix = "solution-catalog/";

    private string Bucket => options.Value.SitesBucket;

    /// <param name="Id">The solution's id, the same in every workspace it is installed in.</param>
    public sealed record Entry(Guid Id, string UniqueName, string DisplayName, string Version, string? Publisher, DateTimeOffset PublishedAt);

    [GeneratedRegex("^[a-z][a-z0-9-]{1,62}$")]
    private static partial Regex Name();

    private static string Key(string name, string version, string ext) => $"{Prefix}{name}/{version}.{ext}";

    /// <summary>Publishes a package; refused when it is not one, or that version is published already.</summary>
    public async Task<Entry> PublishAsync(Stream upload, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dcms-catalog-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var file = File.Create(path)) await upload.CopyToAsync(file, ct);
            SolutionManifest manifest;
            await using (var package = await packages.OpenAsync(File.OpenRead(path), ct))
            {
                if (package.Read.Errors is [var error, ..]) throw new EnvironmentMigrationException("environments.errors.notChecked", error);
                manifest = package.Manifest;
            }
            if (!Name().IsMatch(manifest.UniqueName)) throw new EnvironmentMigrationException("environments.errors.notAPackage");
            var version = SolutionPackages.ParseVersion(manifest.Version)!.ToString();
            if (await storage.ExistsAsync(Bucket, Key(manifest.UniqueName, version, "json"), ct))
            {
                throw new EnvironmentMigrationException("environments.errors.versionNotHigher", version);
            }
            var entry = new Entry(manifest.Id, manifest.UniqueName, manifest.DisplayName, version, manifest.Publisher?.DisplayName, DateTimeOffset.UtcNow);
            await using (var zip = File.OpenRead(path))
            {
                await storage.PutAsync(Bucket, Key(entry.UniqueName, version, "zip"), zip, zip.Length, "application/zip", ct);
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(entry, JsonSerializerOptions.Web);
            using var meta = new MemoryStream(json);
            // The manifest last: an entry is listed only once its package is there.
            await storage.PutAsync(Bucket, Key(entry.UniqueName, version, "json"), meta, json.Length, "application/json", ct);
            return entry;
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Every published version, newest first per solution.</summary>
    public async Task<List<Entry>> ListAsync(CancellationToken ct)
    {
        var entries = new List<Entry>();
        await foreach (var key in storage.ListKeysAsync(Bucket, Prefix, ct))
        {
            if (!key.EndsWith(".json", StringComparison.Ordinal)) continue;
            await using var stream = await storage.GetAsync(Bucket, key, ct);
            if (await JsonSerializer.DeserializeAsync<Entry>(stream, JsonSerializerOptions.Web, ct) is { } entry) entries.Add(entry);
        }
        return [.. entries.OrderBy(e => e.UniqueName, StringComparer.Ordinal).ThenByDescending(e => SolutionPackages.ParseVersion(e.Version))];
    }

    public async Task<bool> DeleteAsync(string name, string version, CancellationToken ct)
    {
        if (!Name().IsMatch(name) || SolutionPackages.ParseVersion(version) is null) return false;
        if (!await storage.ExistsAsync(Bucket, Key(name, version, "json"), ct)) return false;
        await storage.DeleteAsync(Bucket, Key(name, version, "json"), ct);
        await storage.DeleteAsync(Bucket, Key(name, version, "zip"), ct);
        return true;
    }

    /// <summary>A published package as a temporary file, deleted when the stream is closed; null when there is none.</summary>
    public async Task<Stream?> OpenAsync(string name, string version, CancellationToken ct)
    {
        if (!Name().IsMatch(name) || SolutionPackages.ParseVersion(version) is null) return null;
        if (!await storage.ExistsAsync(Bucket, Key(name, version, "json"), ct)) return null;
        var path = Path.Combine(Path.GetTempPath(), $"dcms-catalog-{Guid.NewGuid():N}.zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await storage.GetToAsync(Bucket, Key(name, version, "zip"), file, ct: ct);
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }
}
