using Dcms.Shared.Data.Tenancy;
using Dcms.AdminApi.Tenancy;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Caching;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Agents;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Plugins;

public static class PluginInstanceEndpoints
{
    /// <summary>
    /// The part of an app's settings its content forms are drawn from: the fields its people added, and
    /// the apps it is linked to. What someone who does not manage plugins gets of them.
    /// </summary>
    internal static string? FormConfig(string? config, PluginManifest? manifest)
    {
        if (config is null || manifest is null || System.Text.Json.Nodes.JsonNode.Parse(config) is not System.Text.Json.Nodes.JsonObject all)
        {
            return null;
        }
        var kept = manifest.ContentTypes.Select(t => t.CustomFields?.ConfigKey)
            .Concat((manifest.Consumes ?? []).Select(c => c.BindingConfigKey)).ToHashSet();
        foreach (var key in all.Select(p => p.Key).Where(k => !kept.Contains(k)).ToList())
        {
            all.Remove(key);
        }
        return all.ToJsonString();
    }

    public static IEndpointRouteBuilder MapPluginEndpoints(this IEndpointRouteBuilder app)
    {
        // Catalog of installed plugins (manifests) for config forms + permission UI.
        app.MapGet("/api/admin/plugins/catalog", (IPluginCatalog catalog) =>
            Results.Ok(catalog.Manifests.Select(ToManifestDto)))
            .RequireAuthorization()
            .Cli("plugins.catalog", "Every plugin this platform offers, with its settings schema and permissions.", CliRisk.Read);

        app.MapGet("/api/admin/plugins/instances", async (
            CmsDbContext db, Dcms.Shared.Data.Platform.PlatformDbContext platform, PluginRegistry registry,
            System.Security.Claims.ClaimsPrincipal user, CurrentUser me, ITenantContext tenant,
            Dcms.Shared.Security.Authorization.IPermissionResolver permissions, CancellationToken ct) =>
        {
            // Writing content and building pages start from this list too; an app's settings stay its managers'.
            var held = me.IsSuperAdmin || tenant.TenantId is not { } tenantId
                ? new HashSet<string>() : await permissions.GetPermissionsAsync(tenantId, me.RequireUserId(), ct);
            var manages = me.IsSuperAdmin || held.Contains(PlatformPermissions.PluginsManage);
            if (!manages && !held.Contains(PlatformPermissions.ContentRead) && !held.Contains(PlatformPermissions.SiteEdit))
            {
                return Results.Forbid();
            }
            // An agent reads an app's settings only where its AI tools are on, as the assistant does (dcms.plugins@1).
            var agent = user.IsAgent();
            var instances = await db.PluginInstances
                .OrderBy(p => p.Slug)
                .Select(p => new
                {
                    id = p.Id,
                    pluginId = p.PluginId,
                    slug = p.Slug,
                    name = p.Name,
                    description = p.Description,
                    enabled = p.Enabled,
                    aiToolsEnabled = p.AiToolsEnabled,
                    // ADR 0047: the version the app is pinned to; switched off for want of an upgrade.
                    pluginVersion = p.PluginVersion,
                    disabledForUpgrade = p.DisabledForUpgrade,
                    // The config drives more than its own edit form: a content type
                    // with admin-defined fields keeps their definitions here, and
                    // Events resolves its Roster instance through rosterSlug.
                    config = agent && !p.AiToolsEnabled ? null : p.ConfigJson,
                })
                .ToListAsync(ct);
            // ADR 0047: an app on an older major is supported until its major's newest release is.
            var olderMajors = instances
                .Where(i => registry.Find(i.pluginId) is { } m && !string.IsNullOrEmpty(i.pluginVersion)
                            && PluginVersions.Major(i.pluginVersion) < PluginVersions.Major(m.Version))
                .Select(i => i.pluginId).Distinct().ToList();
            var releases = olderMajors.Count == 0 ? [] : await platform.PluginReleases.AsNoTracking()
                .Where(r => olderMajors.Contains(r.PluginId)).ToListAsync(ct);
            return Results.Ok(instances.Select(i => new
            {
                i.id, i.pluginId, i.slug, i.name, i.description, i.enabled, i.aiToolsEnabled, i.pluginVersion, i.disabledForUpgrade,
                config = manages ? i.config : FormConfig(i.config, registry.Find(i.pluginId)),
                supportEndsAt = releases.Where(r => r.PluginId == i.pluginId && !string.IsNullOrEmpty(i.pluginVersion) && r.Major == PluginVersions.Major(i.pluginVersion))
                    .OrderByDescending(r => r.Minor).ThenByDescending(r => r.Patch).FirstOrDefault()?.SupportEnds,
            }));
        }).RequireAuthorization()
          .Cli("plugins.list", "The plugin instances (apps) installed in this workspace, enabled or not.", CliRisk.Read);

        // Install, configure, enable: PluginInstanceService, shared with dcms.plugins@1.
        app.MapPost("/api/admin/plugins/instances", (CreateInstanceRequest body, PluginInstanceService plugins, CancellationToken ct) =>
            Run(async () =>
            {
                var instance = await plugins.CreateAsync(body.PluginId, body.Slug, body.Name, body.Description, body.Config, ct);
                return Results.Created($"/api/admin/plugins/instances/{instance.Id}", new { id = instance.Id });
            })).RequirePermission(PlatformPermissions.PluginsManage).WithAudit(AuditActions.PluginInstanceCreated, "plugin_instance")
            .ManagedByDeployments("plugins")
            .Cli("plugins.install", "Installs a plugin as a new app. Agents use the dcms.plugins contract, which keeps AI settings to people.", CliRisk.Dangerous, humanOnly: true);

        app.MapPut("/api/admin/plugins/instances/{id:guid}", (Guid id, UpdateInstanceRequest body, PluginInstanceService plugins, CancellationToken ct) =>
            Run(async () => await plugins.UpdateAsync(id, body.Name, body.Description, body.Config, body.AiToolsEnabled, ct) is null
                ? Results.NotFound()
                : Results.NoContent()))
            .RequirePermission(PlatformPermissions.PluginsManage).WithAudit(AuditActions.PluginInstanceUpdated, "plugin_instance")
            .ManagedByDeployments("plugins")
            .Cli("plugins.update", "Changes an app's name, description, settings or AI tools switch. Agents use the dcms.plugins contract, which never flips the AI switch.", CliRisk.Dangerous, humanOnly: true);

        app.MapPost("/api/admin/plugins/instances/{id:guid}/{action}", (Guid id, string action, PluginInstanceService plugins, CancellationToken ct) =>
            action is not ("enable" or "disable")
                ? Task.FromResult(Results.NotFound())
                : Run(async () => await plugins.SetEnabledAsync(id, action == "enable", ct) is null ? Results.NotFound() : Results.NoContent()))
            .RequirePermission(PlatformPermissions.PluginsManage).WithAudit(AuditActions.PluginInstanceActioned, "plugin_instance")
            .ManagedByDeployments("plugins")
            .Cli("plugins.action", "Enables or disables an app (action: enable, disable). Agents use the dcms.plugins contract.", CliRisk.Dangerous, humanOnly: true);

        // ADR 0047: what an upgrade to the version the platform runs would do, then do it (a job).
        app.MapGet("/api/admin/plugins/instances/{id:guid}/upgrade", async (
            Guid id, PluginUpgrades upgrades, CmsDbContext db, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct) =>
            await upgrades.PlanAsync(id, ct) is { } plan ? Results.Ok(await RedactedAsync(db, user, plan, ct)) : Results.NotFound())
            .RequirePermission(PlatformPermissions.PluginsManage)
            .Cli("plugins.upgrade-plan", "What upgrading an app to the plugin version this platform runs would change, and what stops it.", CliRisk.Read);

        app.MapPost("/api/admin/plugins/instances/{id:guid}/upgrade", async (
            Guid id, PluginUpgrades upgrades, ITenantContext tenant, Dcms.Shared.Jobs.IJobQueue jobs, CmsDbContext db,
            System.Security.Claims.ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await upgrades.PlanAsync(id, ct) is not { } found) return Results.NotFound();
            var plan = await RedactedAsync(db, user, found, ct);
            if (!plan.Needed) return Results.Conflict(new { error = $"This app already runs {plan.To}.", plan });
            if (!plan.Ready(unattended: false)) return Results.Conflict(new { error = string.Join(" ", plan.Problems), plan });
            var job = await jobs.EnqueueAsync(new Dcms.Shared.Jobs.JobSpec(
                PluginUpgradePayload.Kind, tenant.TenantId!.Value, new PluginUpgradePayload(id),
                "jobs.kinds.pluginUpgrade.title", Params: new { app = plan.Slug, to = plan.To },
                RequiredPermission: PlatformPermissions.PluginsManage,
                DedupeKey: $"plugins.upgrade:{id:N}:{plan.From}:{plan.To}", MaxAttempts: 2), ct);
            return Results.Accepted(value: new { jobId = job.Id });
        }).RequirePermission(PlatformPermissions.PluginsManage)
          .AuditExempt("The plugins.upgrade job records the upgrade.")
          .ManagedByDeployments("plugins")
          .Cli("plugins.upgrade", "Upgrades an app to the plugin version this platform runs (a job). Check plugins.upgrade-plan first.", CliRisk.Dangerous);

        return app;
    }

    private static async Task<PluginUpgradePlan> RedactedAsync(CmsDbContext db, System.Security.Claims.ClaimsPrincipal user, PluginUpgradePlan plan, CancellationToken ct) =>
        PluginUpgrades.For(user, plan, await db.PluginInstances.Where(p => p.Id == plan.InstanceId).Select(p => p.AiToolsEnabled).FirstOrDefaultAsync(ct));

    private static async Task<IResult> Run(Func<Task<IResult>> call)
    {
        try
        {
            return await call();
        }
        catch (PluginInstanceRefusal refusal)
        {
            return Results.Json(refusal.Body, statusCode: refusal.Status);
        }
    }

    private static object ToManifestDto(PluginManifest m) => new
    {
        id = m.Id,
        name = m.Name,
        version = m.Version,
        description = m.Description,
        allowMultipleInstances = m.AllowMultipleInstances,
        configJsonSchema = m.ConfigJsonSchema,
        permissions = m.Permissions.Select(p => new { p.Action, p.DisplayName }),
        // Contracts (docs/adr/0016): what this plugin offers and what it needs.
        provides = (m.Provides ?? []).Select(p => ContractIds.Of(p.Contract)),
        consumes = (m.Consumes ?? []).Select(c => new { c.ContractId, c.Optional, c.BindingConfigKey }),
        publicConfigKeys = m.PublicConfigKeys,
        contentTypes = m.ContentTypes.Select(t => new
        {
            t.Name,
            t.Searchable,
            t.SlugField,
            // Tells the editor to render the admin-defined fields declared in the
            // instance config alongside the plugin's own.
            customFields = t.CustomFields is null ? null : new
            {
                t.CustomFields.ValuesField,
                t.CustomFields.ConfigKey,
            },
            // Field definitions drive the schema-driven content editor in the SPA.
            fields = t.Fields.Select(f => new
            {
                f.Name,
                type = f.Type.ToString(),
                f.Required,
                f.Description,
                reference = f.Reference is null ? null : new
                {
                    f.Reference.TargetPluginId,
                    f.Reference.ContentType,
                    mediaCategory = f.Reference.MediaCategory?.ToString(),
                },
            }),
        }),
    };

    private sealed record CreateInstanceRequest(string PluginId, string Slug, string? Name, string? Description, string? Config);
    private sealed record UpdateInstanceRequest(string? Name, string? Description, string? Config, bool? AiToolsEnabled = null);
}
