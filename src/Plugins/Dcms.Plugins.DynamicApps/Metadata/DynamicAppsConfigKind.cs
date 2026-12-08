using System.Text.Json;
using Dcms.Plugins.DynamicApps.Api;
using Dcms.Plugins.DynamicApps.Api.Model;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.DynamicApps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Dcms.Shared.Data;
namespace Dcms.Plugins.DynamicApps.Metadata;

/// <summary>
/// Each application's published configuration — tables, views, flows, security — by its
/// instance's slug (ADR 0026). Records are data and never move. Applied as a new published
/// revision through <see cref="ConfigurationService.ImportAsync"/>, held to every check a person's
/// publish is, its flows' permissions vouched for by whoever deploys it.
/// </summary>
// rls: EnvironmentMigrator calls every kind inside RlsScope.Environment, the environment it works
// on; IgnoreTenantFilter drops only the tenant filter, so queries stay in that environment.
internal sealed class DynamicAppsConfigKind(
    AppsDbContext apps, CmsDbContext cms, PluginContextFactory contexts, IServiceProvider services) : IEnvironmentConfigKind
{
    public string Kind => "dynamic-apps";

    /// <summary>One file per table, relationship, choice set, view and flow (ADR 0044).</summary>
    public IConfigFileCodec Codec { get; } = new DynamicAppsFileCodec();

    public string? Permission => DynamicAppsPermissions.Publish;

    /// <summary>An item is an application, by its instance's slug: the permission is held on it.</summary>
    public string? InstanceOf(string key) => key;

    public async Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct)
    {
        var instances = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.PluginId == DynamicAppsPlugin.PluginId)
            .ToDictionaryAsync(p => p.Id, p => p, ct);
        var published = await (
                from a in apps.Apps.IgnoreTenantFilter().AsNoTracking()
                join r in apps.Revisions.IgnoreTenantFilter().AsNoTracking() on a.PublishedRevisionId equals r.Id
                where a.TenantId == tenantId && r.TenantId == tenantId
                select new { a.InstanceId, r.Snapshot })
            .ToListAsync(ct);
        return published
            .Where(p => instances.ContainsKey(p.InstanceId))
            // Through the model, as this code writes it: a snapshot saved by an older version
            // (before a field existed) must not differ from the same model saved by this one.
            .Select(p => new EnvironmentConfigItem(instances[p.InstanceId].Slug,
                JsonDocument.Parse(ConfigJson.Canonical(ConfigJson.Parse(p.Snapshot))).RootElement.Clone())
            {
                Label = instances[p.InstanceId].Name,
            })
            .ToList();
    }

    public async Task<IReadOnlyCollection<string>> PermissionsForAsync(Guid tenantId, string key, JsonElement value, CancellationToken ct)
    {
        using var scope = await ScopeAsync(tenantId, key, ct);
        return await scope.ServiceProvider.GetRequiredService<ConfigurationService>().NeededPermissionsAsync(value.GetRawText(), ct);
    }

    public async Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct)
    {
        // An application is never unpublished: one that goes, goes with its instance, which the
        // plugins kind switches off (a rollback of the deployment that brought it).
        if (value is null) return;

        using var scope = await ScopeAsync(tenantId, key, ct);
        var config = scope.ServiceProvider.GetRequiredService<ConfigurationService>();
        var snapshot = value.Value.GetRawText();
        // Only what the deployer was checked to hold: a need that appears only now (an earlier
        // write in this deployment offered a new action) is not vouched, and the import refuses it.
        var needed = await config.NeededPermissionsAsync(snapshot, ct);
        var vouched = needed.Where(p => context.Held?.Contains(p) ?? true).ToHashSet(StringComparer.Ordinal);
        PublishResult result;
        try
        {
            result = await config.ImportAsync(snapshot, "Deployed from another environment", vouched, ct);
        }
        catch (ContractConflictException ex)
        {
            throw new EnvironmentConfigException(ex.Message);
        }
        if (!result.Published)
        {
            var first = result.Issues.FirstOrDefault(i => i.Severity == IssueSeverity.Error);
            throw new EnvironmentConfigException(first is null ? "it did not pass validation" : $"{first.Path}: {first.Message}");
        }
    }

    private Task<IServiceScope> ScopeAsync(Guid tenantId, string slug, CancellationToken ct) =>
        InstanceScopeAsync(contexts, services, tenantId, slug, ct);

    /// <summary>A scope serving <paramref name="slug"/>'s instance, as a plugin job's would.</summary>
    internal static async Task<IServiceScope> InstanceScopeAsync(
        PluginContextFactory contexts, IServiceProvider services, Guid tenantId, string slug, CancellationToken ct)
    {
        var instance = await contexts.FindAnyInstanceAsync(tenantId, slug, ct);
        if (instance is null || instance.PluginId != DynamicAppsPlugin.PluginId)
        {
            throw new EnvironmentConfigException($"there is no Dynamic Apps app '{slug}' here");
        }
        var scope = services.CreateScope();
        // The new scope's factory: this deployment may have just enabled the instances it reaches.
        scope.ServiceProvider.GetRequiredService<PluginContextAccessor>().Current =
            await scope.ServiceProvider.GetRequiredService<PluginContextFactory>()
                .CreateAsync(tenantId, DynamicAppsPlugin.PluginId, instance, PluginActor.System, ct);
        return scope;
    }
}
