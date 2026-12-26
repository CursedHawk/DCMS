using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Plugins;

/// <summary>
/// Records every plugin version this platform runs (ADR 0047): its package goes to the plugins
/// bucket and a write-once row to <c>platform.plugin_releases</c>. Each environment fills its own
/// store from the versions it actually ran, with no step on a host. The first build of a version is
/// the one of record; a later build of the same version leaves it.
///
/// <para>A new major starts the support window of the majors before it (the new release's
/// <see cref="PluginManifest.PreviousSupportDays"/>); a newer minor or patch ends its own major's
/// older releases at once, since apps move forward to it.</para>
/// </summary>
public sealed class PluginReleases(
    PluginRegistry registry, PlatformDbContext db, IObjectStorage storage, IOptions<StorageOptions> options,
    TimeProvider clock, ILogger<PluginReleases> logger, Dcms.PluginSdk.Runtime.Versions.InstalledPluginVersions? installedOlder = null)
{
    public async Task<int> PublishAsync(CancellationToken ct)
    {
        var known = await db.PluginReleases.AsNoTracking().Select(r => new { r.PluginId, r.Version, r.Sha256 }).ToListAsync(ct);
        var published = 0;
        // The running builds, and the older versions of installed plugins kept beside them.
        var builds = registry.Plugins.Select(p => (Plugin: p, Installed: registry.SourceOf(p.Manifest.Id) == "installed"))
            .Concat((installedOlder?.Older ?? []).Select(p => (Plugin: p, Installed: true)))
            .OrderBy(b => b.Plugin.Manifest.Id, StringComparer.Ordinal);
        foreach (var (plugin, installed) in builds)
        {
            var manifest = plugin.Manifest;
            byte[] package;
            try
            {
                package = PluginPackages.Build(plugin, installed);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Plugin {Plugin} {Version} could not be packaged.", manifest.Id, manifest.Version);
                continue;
            }
            var sha = PluginPackages.Sha256(package);
            if (known.FirstOrDefault(r => r.PluginId == manifest.Id && r.Version == manifest.Version) is { } recorded)
            {
                if (recorded.Sha256 != sha)
                {
                    logger.LogInformation("Plugin {Plugin} {Version} was rebuilt with other bytes; the first build stays the release.", manifest.Id, manifest.Version);
                }
                continue;
            }
            if (await RecordAsync(manifest, installed ? "installed" : "builtin", package, sha, ct)) published++;
        }
        return published;
    }

    private async Task<bool> RecordAsync(PluginManifest manifest, string source, byte[] package, string sha, CancellationToken ct)
    {
        // The hash in the key: two first runs racing with different bytes never overwrite each other.
        var key = $"{manifest.Id}/{manifest.Version}/{sha}.zip";
        using (var stream = new MemoryStream(package, writable: false))
        {
            await storage.PutAsync(options.Value.PluginsBucket, key, stream, package.Length, "application/zip", ct);
        }
        var v = PluginVersions.TryParse(manifest.Version, out var parsed) ? parsed : default;
        var now = clock.GetUtcNow();
        var added = new PluginRelease
        {
            PluginId = manifest.Id, Version = manifest.Version, Major = v.Major, Minor = v.Minor, Patch = v.Patch,
            Source = source, Sha256 = sha, ObjectKey = key, Size = package.Length, PublishedAt = now,
            PreviousSupportDays = manifest.PreviousSupportDays,
        };
        db.PluginReleases.Add(added);
        var others = await db.PluginReleases.Where(r => r.PluginId == manifest.Id && r.Version != manifest.Version).ToListAsync(ct);
        foreach (var release in others.Where(r => r.SupportEndsAt == null && PluginVersions.Compare(r.Version, manifest.Version) < 0))
        {
            release.SupportEndsAt = release.Major < v.Major ? now.AddDays(manifest.PreviousSupportDays) : now;
        }
        // Recorded after a newer one (an older installed version kept beside it): superseded already.
        if (others.Where(r => PluginVersions.Compare(r.Version, manifest.Version) > 0)
                .OrderBy(r => r.Major).ThenBy(r => r.PublishedAt).ToList() is { Count: > 0 } newers)
        {
            added.SupportEndsAt = newers.FirstOrDefault(r => r.Major > v.Major) is { } successor
                ? successor.PublishedAt.AddDays(successor.PreviousSupportDays)
                : now;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Another worker recorded it first; its package is the release.
            db.ChangeTracker.Clear();
            return false;
        }
        logger.LogInformation("Plugin {Plugin} {Version} released ({Size} bytes, {Source}).", manifest.Id, manifest.Version, package.Length, source);
        return true;
    }
}
