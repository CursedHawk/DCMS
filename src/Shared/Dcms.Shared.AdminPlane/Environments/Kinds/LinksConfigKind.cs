using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Caching;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Environments.Kinds;

/// <summary>
/// Environment links as configuration (ADR 0028): what development uses of a service environment
/// is set up there, and deploys with the rest. Keyed <c>{kind}/{reference}/{target key}</c>: the
/// target is a link reference (ADR 0045), which each environment binds to an environment of its
/// own (<see cref="TenantEnvironment.LinkReferences"/>), else the environment of that name -- so
/// the same link points at development's service from development and production's from production.
/// A link that would point an environment at itself is no link there, and is left out.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
public sealed class LinksConfigKind(
    TenancyDbContext db, Dcms.Shared.Data.Cms.CmsDbContext cms, EnvironmentStore environments, ICacheService cache,
    Dcms.Shared.Security.Authorization.IPermissionResolver permissions, IEnumerable<IEnvironmentLinksObserver> observers, Dcms.PluginSdk.Runtime.PluginRegistry registry,
    IEnumerable<IEnvironmentLinkTables> linkTables) : IEnvironmentConfigKind
{
    public string Kind => "links";

    public string? Permission => PlatformPermissions.EnvironmentsManage;

    // After everything a link could name in this environment.
    public int Order => 90;

    private sealed record Value(string Access, List<string> Grants);

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var here = RlsScope.EnvironmentFor(tenantId) ?? tenantId;
        var all = await environments.ListAsync(tenantId, ct);
        var names = all.ToDictionary(e => e.Id, e => e.Name);
        // A target bound to a reference here is named by it (the first, when several are).
        foreach (var (reference, target) in (all.FirstOrDefault(e => e.Id == here)?.LinkReferences() ?? [])
                     .OrderByDescending(r => r.Key, StringComparer.Ordinal))
        {
            if (names.ContainsKey(target)) names[target] = reference;
        }
        var links = await db.EnvironmentLinks.IgnoreTenantFilter().AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.EnvironmentId == here).ToListAsync(ct);
        return links.Where(l => names.ContainsKey(l.TargetEnvironmentId))
            .Select(l => new EnvironmentConfigItem(
                $"{l.Kind}/{names[l.TargetEnvironmentId]}/{l.TargetKey}",
                JsonSerializer.SerializeToElement(new Value(l.Access.ToString(), l.Grants.Order(StringComparer.Ordinal).ToList())))
            {
                Label = $"{l.Kind}: {names[l.TargetEnvironmentId]}{(l.TargetKey is null ? "" : $" / {l.TargetKey}")}",
            })
            .ToList();
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        var here = RlsScope.EnvironmentFor(tenantId) ?? tenantId;
        var parts = key.Split('/', 3);
        if (parts.Length != 3) throw new EnvironmentConfigException($"'{key}' is not a link");
        var (kind, environment, targetKey) = (parts[0], parts[1], parts[2].Length == 0 ? null : parts[2]);
        var consumer = await environments.GetAsync(tenantId, here, ct)
                       ?? throw new EnvironmentConfigException("this environment is gone");
        var target = (consumer.LinkReferences().TryGetValue(environment, out var bound) ? await environments.GetAsync(tenantId, bound, ct) : null)
                     ?? await environments.FindAsync(tenantId, environment, ct)
                     ?? throw new EnvironmentConfigException($"the link reference '{environment}' is bound to no environment here");
        if (target.Id == here) return;

        // Who may link anything is decided in production, whichever environment the link lands in,
        // as on the links screen; a deployment is not a way round it.
        if (context.UserId is { } userId)
        {
            using var production = RlsScope.Environment(tenantId, tenantId);
            if (!(await permissions.GetPermissionsAsync(tenantId, userId, ct)).Contains(PlatformPermissions.EnvironmentsManage))
            {
                throw new EnvironmentConfigException("links are set up by whoever holds environments:manage in production");
            }
        }
        var link = await db.EnvironmentLinks.IgnoreTenantFilter()
            .FirstOrDefaultAsync(l => l.TenantId == tenantId && l.EnvironmentId == here && l.Kind == kind
                                      && l.TargetEnvironmentId == target.Id && l.TargetKey == targetKey, ct);
        if (value is null)
        {
            if (link is not null) db.EnvironmentLinks.Remove(link);
        }
        else
        {
            var wanted = value.Value.Deserialize<Value>()!;
            var (rules, refused) = await Tenancy.EnvironmentLinkRules.CheckAsync(db, cms, registry, linkTables, consumer, target,
                kind, targetKey, wanted.Access, wanted.Grants, link?.Id, ct);
            if (refused is not null) throw new EnvironmentConfigException($"link '{key}': {refused.Error}");
            if (link is null)
            {
                link = new EnvironmentLink
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = here, Kind = rules!.Kind, TargetEnvironmentId = target.Id,
                    TargetKey = rules.TargetKey,
                };
                db.EnvironmentLinks.Add(link);
            }
            (link.Access, link.Grants) = (rules!.Access, rules.Grants);
        }
        await db.SaveChangesAsync(ct);
        await cache.RemoveAsync(EnvironmentLinkKinds.CacheKey(here), ct);
        foreach (var observer in observers) await observer.LinkChangedAsync(tenantId, here, target.Id, kind, ct);
    }
}
