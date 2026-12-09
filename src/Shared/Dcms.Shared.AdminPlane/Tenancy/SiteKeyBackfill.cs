using Dcms.Shared.Audit;
using System.Text.Json.Nodes;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// ADR 0044 GC0.5: a site whose key across environments is still its first row's id gets a
/// readable one, a slug of its name unique in the workspace, in every environment at once, and
/// so does everything that names a site by that key: environment baselines (values and ids), the
/// migrations' recorded changes, ownership policies, Google Analytics' site map. Runs on every
/// startup; once no key is an id it does nothing. A workspace already in git keeps its keys: there
/// they are file names in its history, and renaming is a commit, not a backfill.
/// </summary>
public static class SiteKeyBackfill
{
    public static async Task ApplyAsync(TenancyDbContext db, SitesDbContext sites, CmsDbContext cms, IAuditRecorder audit, ILogger logger, CancellationToken ct)
    {
        using var rls = RlsScope.Platform();
        var inGit = (await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.GitConfigAt != null).Select(t => t.Id).ToListAsync(ct))
            .Select(Guid.Parse).ToHashSet();
        var rows = await sites.Sites.IgnoreTenantFilter().AsNoTracking()
            .Select(s => new { s.Id, s.TenantId, s.EnvironmentId, s.Name, s.EnvironmentKey }).ToListAsync(ct);
        var renames = new Dictionary<Guid, Dictionary<string, string>>();
        // Ordered, so a run cut short picks the same keys the next time.
        foreach (var tenant in rows.Where(r => !inGit.Contains(r.TenantId)).GroupBy(r => r.TenantId))
        {
            var groups = tenant.GroupBy(r => r.EnvironmentKey ?? r.Id.ToString()).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            var taken = groups.Select(g => g.Key).Where(k => !Guid.TryParse(k, out _)).ToHashSet(StringComparer.Ordinal);
            foreach (var g in groups.Where(g => Guid.TryParse(g.Key, out _)))
            {
                // The name production knows it by, else any environment's.
                var name = (g.FirstOrDefault(r => r.EnvironmentId == r.TenantId) ?? g.OrderBy(r => r.Id).First()).Name;
                (renames.TryGetValue(tenant.Key, out var map) ? map : renames[tenant.Key] = new(StringComparer.Ordinal))[g.Key] = SiteKeys.Unique(name, taken);
            }
        }
        if (renames.Count == 0) return;

        foreach (var (tenantId, map) in renames)
        {
            // What names a site first, the sites last: until a site is renamed, the next start renames
            // everything again (what already moved matches no old key) and then the site.
            foreach (var (from, to) in map)
            {
                await db.EnvironmentPolicies.IgnoreTenantFilter()
                    .Where(p => p.TenantId == tenantId && p.Kind == "sites" && p.ItemKey == from)
                    .ExecuteUpdateAsync(p => p.SetProperty(x => x.ItemKey, to), ct);
            }
            foreach (var baseline in await db.EnvironmentBaselines.IgnoreTenantFilter().Where(b => b.TenantId == tenantId).ToListAsync(ct))
            {
                baseline.ItemsJson = RenameKeys(baseline.ItemsJson, map);
                baseline.IdsJson = RenameKeys(baseline.IdsJson, map);
            }
            // ChangesJson is jsonb: filtered here, not in SQL.
            foreach (var migration in (await db.EnvironmentMigrations.IgnoreTenantFilter().Where(m => m.TenantId == tenantId).ToListAsync(ct))
                         .Where(m => m.ChangesJson.Contains("\"sites\"", StringComparison.Ordinal)))
            {
                migration.ChangesJson = RenameChanges(migration.ChangesJson, map);
            }
            await db.SaveChangesAsync(ct);
            // Plugin settings keyed by site (Google Analytics' "sites" map): any instance's, since a site id
            // is a GUID nothing else is keyed by.
            foreach (var instance in (await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.TenantId == tenantId).ToListAsync(ct))
                         .Where(p => p.ConfigJson is { } c && map.Keys.Any(k => c.Contains(k, StringComparison.OrdinalIgnoreCase))))
            {
                // Tenant-written: a value that does not parse is left as it is, never a failed start.
                try
                {
                    instance.ConfigJson = RenameKeys(instance.ConfigJson!, map);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
                {
                    logger.LogWarning(ex, "Plugin instance {Instance} of tenant {Tenant}: settings unreadable, site keys left in them.", instance.Id, tenantId);
                }
            }
            await cms.SaveChangesAsync(ct);
            foreach (var (from, to) in map)
            {
                var id = Guid.Parse(from);
                await sites.Sites.IgnoreTenantFilter()
                    .Where(s => s.TenantId == tenantId && (s.EnvironmentKey == from || (s.EnvironmentKey == null && s.Id == id)))
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.EnvironmentKey, to), ct);
            }
            // The per-row UPDATEs above say only that rows changed; this says what they became.
            audit.Record(AuditActions.SiteUpdated)
                .InTenant(tenantId)
                .With("keys_renamed", map.Select(m => $"{m.Key} -> {m.Value}").ToList())
                .With("reason", "sites get readable keys across environments (ADR 0044)");
            logger.LogInformation("Gave {Count} sites of tenant {Tenant} readable keys: {Keys}", map.Count, tenantId,
                string.Join(", ", map.Select(m => $"{m.Key} → {m.Value}")));
        }
    }

    /// <summary><c>{kind: {key: …}}</c> with the sites' keys renamed.</summary>
    public static string RenameKeys(string json, IReadOnlyDictionary<string, string> map)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root["sites"] is not JsonObject old) return json;
        var renamed = new JsonObject();
        foreach (var (key, value) in old.ToList())
        {
            old.Remove(key);
            renamed[map.GetValueOrDefault(key, key)] = value;
        }
        root["sites"] = renamed;
        return root.ToJsonString();
    }

    /// <summary>A migration's recorded changes, its sites' keys (and previous keys) renamed.</summary>
    public static string RenameChanges(string json, IReadOnlyDictionary<string, string> map)
    {
        if (JsonNode.Parse(json) is not JsonArray changes) return json;
        foreach (var change in changes.OfType<JsonObject>().Where(c => c["kind"]?.GetValue<string>() == "sites"))
        {
            foreach (var field in new[] { "key", "previousKey" })
            {
                if (change[field] is JsonValue v && v.TryGetValue<string>(out var key) && map.TryGetValue(key, out var to)) change[field] = to;
            }
        }
        return changes.ToJsonString();
    }
}
