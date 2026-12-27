using System.Text.Json;
using Dcms.AdminApi.Cms;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments.Kinds;

/// <summary>
/// The manual order of a collection, keyed <c>{appSlug}/{type}</c>: the slugs of its published
/// items, first to last. Drafts are left out, as <see cref="ContentConfigKind"/> leaves them; a
/// slug the target does not have is passed over, and what only the target has comes after.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
public sealed class ContentOrderConfigKind(CmsDbContext db, AuditScope audit) : IEnvironmentConfigKind
{
    public string Kind => "content-order";

    public string? Permission => PlatformPermissions.ContentPublish;

    // After the content it orders (60).
    public int Order => 61;

    public IEnumerable<ConfigReference> References(string key, JsonElement value) =>
        key.IndexOf('/') is > 0 and var i ? [new ConfigReference("plugins", key[..i])] : [];

    public IEnumerable<string> Validate(string key, JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String)
            ? [] : ["must be a list of the items' slugs"];

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var placed = await db.ContentItems.IgnoreTenantFilter().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Position != null && c.PublishedVersionId != null)
            .Join(db.PluginInstances.IgnoreTenantFilter(), c => c.PluginInstanceId, p => p.Id, (c, p) => new { App = p.Slug, c.ContentType, c.Slug, c.Position })
            .OrderBy(c => c.Position)
            .ToListAsync(ct);
        return placed.GroupBy(c => $"{c.App}/{c.ContentType}")
            .Select(g => new EnvironmentConfigItem(g.Key, JsonSerializer.SerializeToElement(g.Select(c => c.Slug))) { Label = g.Key })
            .ToList();
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        if (key.Split('/', 2) is not [var app, var type]) throw new EnvironmentConfigException($"'{key}' is not a collection");
        var instance = await db.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Slug == app).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
        if (instance is not { } instanceId)
        {
            if (value is null) return;
            throw new EnvironmentConfigException($"there is no app '{app}' here for '{key}'; deploy the app first");
        }
        var ids = await db.ContentItems.IgnoreTenantFilter().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.PluginInstanceId == instanceId && c.ContentType == type)
            .ToDictionaryAsync(c => c.Slug, c => c.Id, ct);
        var ordered = value is null ? [] : value.Value.EnumerateArray().Select(s => s.GetString()!).Distinct().Where(ids.ContainsKey).Select(s => ids[s]);
        await CollectionOrder.WriteAsync(db, audit, tenantId, instanceId, type, ordered, ct);
    }
}
