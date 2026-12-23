using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Environments.Kinds;

/// <summary>
/// Published content as a kind (ADR 0028): an item keyed <c>{appSlug}/{type}/{slug}</c>, its value
/// the published version's data. Applying publishes it through the ordinary path -- a new version,
/// the outbox, the site build after it; a removal unpublishes, never deletes. Drafts stay each
/// environment's own.
///
/// <para>A reference to another content item is the source's id, which means nothing in the
/// target: it is exported as <c>@content:{key}</c> and resolved to the target's item of that key on
/// apply, created as an empty draft when the target does not have it yet (the same deployment
/// usually brings it). A media file is named by its hash, <c>@media:{sha256}</c>
/// (<see cref="Config.ContentMedia"/>), and resolved to the library's file of that hash: the same
/// asset within a workspace, the copy a package brought in another.</para>
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
public sealed class ContentConfigKind(CmsDbContext db, IPluginCatalog catalog, Dcms.Shared.Data.Media.MediaDbContext media) : IEnvironmentConfigKind
{
    public const string RefPrefix = "@content:";

    public string Kind => "content";

    public string? Permission => PlatformPermissions.ContentPublish;

    // After plugins (20), whose instances hold the content.
    public int Order => 60;

    /// <summary>An entry lives in its app: <c>{app}/{type}/{slug}</c>.</summary>
    public IEnumerable<ConfigReference> References(string key, JsonElement value) =>
        key.IndexOf('/') is > 0 and var i ? [new ConfigReference("plugins", key[..i])] : [];

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var keys = await KeysAsync(tenantId, ct);
        // ponytail: every published item's data on every export; page or hash it if a workspace's content outgrows memory.
        var published = await db.ContentItems.IgnoreTenantFilter().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.PublishedVersionId != null)
            .Join(db.ContentVersions.IgnoreTenantFilter(), c => c.PublishedVersionId, v => v.Id, (c, v) => new { c.Id, v.DataJson })
            .ToListAsync(ct);
        var data = published.Where(p => keys.ContainsKey(p.Id)).Select(p => (p.Id, Node: JsonNode.Parse(p.DataJson))).ToList();
        var ids = new HashSet<Guid>();
        foreach (var (_, node) in data) Config.ContentMedia.CollectIds(node, ids);
        ids.ExceptWith(keys.Keys);
        var hashes = await Config.ContentMedia.HashesOfAsync(media, tenantId, ids, ct);
        return data
            .Select(p => new EnvironmentConfigItem(keys[p.Id],
                JsonSerializer.SerializeToElement(Mark(p.Node, keys, hashes))) { Label = keys[p.Id] })
            .ToList();
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        var item = await FindAsync(tenantId, key, ct);
        if (value is null)
        {
            // Unpublished in the source: unpublished here too. Deleting is each environment's call.
            if (item?.PublishedVersionId is null) return;
            item.PublishedVersionId = null;
            item.Status = ContentStatus.Draft;
            item.PublishedAt = null;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            Outbox(tenantId, Subjects.ContentUnpublished, new ContentUnpublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
                tenantId, item.PluginInstanceId, item.Id, item.ContentType, item.Slug));
            await db.SaveChangesAsync(ct);
            return;
        }

        item ??= await PlaceholderAsync(tenantId, key, ct);
        var wanted = Config.ContentMedia.HashesIn(value.Value).ToHashSet(StringComparer.Ordinal);
        var files = await Config.ContentMedia.FilesAsync(media, tenantId, wanted, ct);
        Guid FileOf(string hash) => files.TryGetValue(hash, out var file) ? file.Id
            : throw new EnvironmentConfigException($"media file {hash[..12]} of '{key}' is not in this workspace's library; import the package that carries it, or upload it");
        var resolved = await ResolveAsync(tenantId, JsonNode.Parse(value.Value.GetRawText()), FileOf, ct);
        // SEC-13, as on every other write: rich-text fields are injected into the published site,
        // and what is sanitized is what this environment's plugin declares, not what the source did.
        var pluginId = await db.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Id == item.PluginInstanceId).Select(p => p.PluginId).FirstAsync(ct);
        var data = resolved is null ? null
            : Cms.ContentRules.SanitizeRichText(JsonSerializer.SerializeToElement(resolved), catalog, pluginId, item.ContentType);
        var next = (await db.ContentVersions.IgnoreTenantFilter()
            .Where(v => v.TenantId == tenantId && v.ItemId == item.Id).MaxAsync(v => (int?)v.VersionNo, ct) ?? 0) + 1;
        var version = new ContentVersion
        {
            Id = Guid.NewGuid(), TenantId = tenantId, ItemId = item.Id, VersionNo = next, DataJson = data?.GetRawText() ?? "{}",
        };
        db.ContentVersions.Add(version);
        item.CurrentDraftVersionId = version.Id;
        item.PublishedVersionId = version.Id;
        item.Status = ContentStatus.Published;
        item.PublishedAt = DateTimeOffset.UtcNow;
        item.UpdatedAt = item.PublishedAt.Value;
        Outbox(tenantId, Subjects.ContentPublished, new ContentPublished(Guid.NewGuid(), DateTimeOffset.UtcNow,
            tenantId, item.PluginInstanceId, item.Id, item.ContentType, item.Slug));
        await db.SaveChangesAsync(ct);
        // Every save looks through all that is tracked: kept, the thousandth item costs a thousand times
        // the first (2026-12-23: 2,100 posts into a new environment took eleven minutes).
        db.ChangeTracker.Clear();
    }

    private void Outbox<T>(Guid tenantId, string subject, T evt) =>
        db.Outbox.Add(new ContentOutboxMessage
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Subject = subject, PayloadJson = JsonSerializer.Serialize(evt),
        });

    /// <summary>Every item's key across environments, by its id here.</summary>
    private async Task<Dictionary<Guid, string>> KeysAsync(Guid tenantId, CancellationToken ct)
    {
        var slugs = await db.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId).ToDictionaryAsync(p => p.Id, p => p.Slug, ct);
        return (await db.ContentItems.IgnoreTenantFilter().AsNoTracking()
                .Where(c => c.TenantId == tenantId)
                .Select(c => new { c.Id, c.PluginInstanceId, c.ContentType, c.Slug })
                .ToListAsync(ct))
            .Where(c => slugs.ContainsKey(c.PluginInstanceId))
            .ToDictionary(c => c.Id, c => $"{slugs[c.PluginInstanceId]}/{c.ContentType}/{c.Slug}");
    }

    /// <summary>The data with every content item's id replaced by its key, and every media file's by its hash.</summary>
    internal static JsonNode? Mark(JsonNode? node, IReadOnlyDictionary<Guid, string> keys, IReadOnlyDictionary<Guid, string>? media = null) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Mark(p.Value, keys, media)))),
        JsonArray a => new JsonArray(a.Select(n => Mark(n, keys, media)).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var id) && keys.TryGetValue(id, out var key)
            => JsonValue.Create(RefPrefix + key),
        JsonValue v when media is { Count: > 0 } && v.TryGetValue<string>(out var s) && Config.ContentMedia.Mark(s, media) is { } marked
            => JsonValue.Create(marked),
        _ => node?.DeepClone(),
    };

    /// <summary>The data with every key put back as this environment's item of that key.</summary>
    private async Task<JsonNode?> ResolveAsync(Guid tenantId, JsonNode? node, Func<string, Guid> fileOf, CancellationToken ct)
    {
        switch (node)
        {
            case JsonObject o:
                var obj = new JsonObject();
                foreach (var (name, child) in o.ToList()) obj[name] = await ResolveAsync(tenantId, child, fileOf, ct);
                return obj;
            case JsonArray a:
                var arr = new JsonArray();
                foreach (var child in a.ToList()) arr.Add(await ResolveAsync(tenantId, child, fileOf, ct));
                return arr;
            case JsonValue v when v.TryGetValue<string>(out var s) && Config.ContentMedia.Resolve(s, fileOf) is { } file:
                return JsonValue.Create(file);
            case JsonValue v when v.TryGetValue<string>(out var s) && s.StartsWith(RefPrefix, StringComparison.Ordinal):
                var key = s[RefPrefix.Length..];
                var target = await FindAsync(tenantId, key, ct) ?? await PlaceholderAsync(tenantId, key, ct);
                return JsonValue.Create(target.Id.ToString());
            default:
                return node?.DeepClone();
        }
    }

    private async Task<ContentItem?> FindAsync(Guid tenantId, string key, CancellationToken ct)
    {
        var (app, type, slug) = Split(key);
        return await db.ContentItems.IgnoreTenantFilter()
            .Where(c => c.TenantId == tenantId && c.ContentType == type && c.Slug == slug
                        && db.PluginInstances.IgnoreTenantFilter().Any(p => p.Id == c.PluginInstanceId && p.Slug == app))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>An empty draft to publish into, or for a reference to point at until its own change arrives.</summary>
    private async Task<ContentItem> PlaceholderAsync(Guid tenantId, string key, CancellationToken ct)
    {
        var (app, type, slug) = Split(key);
        var instance = await db.PluginInstances.IgnoreTenantFilter()
                           .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.Slug == app, ct)
                       ?? throw new EnvironmentConfigException($"there is no app '{app}' here for '{key}'; deploy the app first");
        if (!Cms.ContentRules.PluginDeclaresType(catalog, instance.PluginId, type))
        {
            throw new EnvironmentConfigException($"app '{app}' here has no content type '{type}'");
        }
        var item = new ContentItem
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PluginInstanceId = instance.Id, ContentType = type, Slug = slug,
            Status = ContentStatus.Draft,
        };
        db.ContentItems.Add(item);
        await db.SaveChangesAsync(ct);
        return item;
    }

    private static (string App, string Type, string Slug) Split(string key)
    {
        var parts = key.Split('/', 3);
        return parts.Length == 3 ? (parts[0], parts[1], parts[2]) : throw new EnvironmentConfigException($"'{key}' is not a content key");
    }
}
