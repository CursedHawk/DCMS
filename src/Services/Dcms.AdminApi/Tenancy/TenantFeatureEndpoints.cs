using System.Text.Json;
using Dcms.AdminApi.Plugins;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// What one workspace may use (ADR 0043): each feature with the platform's default and the
/// workspace's override. Console only, delegated by platform-api under platform:tenants:read and
/// platform:tenants:write.
/// </summary>
public static class TenantFeatureEndpoints
{
    /// <param name="Overrides">The whole set: a feature left out is the platform's default.</param>
    public sealed record Update(Dictionary<string, JsonElement>? Overrides);

    private const string ConsoleOnly = "A platform operator route, for the platform console: not a workspace operation.";

    public static IEndpointRouteBuilder MapTenantFeatureEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/tenants/{tenantId:guid}/features", async (
            Guid tenantId, ConsoleCaller console, TenancyDbContext db, IPlatformSettings settings, IPluginCatalog catalog,
            CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await db.Tenants.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is not { } tenant)
            {
                return Results.NotFound();
            }
            var overrides = TenantFeatures.Parse(tenant.FeaturesJson);
            var plugins = catalog.Manifests.OrderBy(m => m.Name).Select(m => new { value = m.Id, label = m.Name }).ToList();
            var modes = Enum.GetNames<SiteRenderMode>().Select(m => new { value = m, label = m }).ToList();
            return Results.Ok(TenantFeatures.All.Select(f =>
            {
                var setting = PlatformSettings.Get(f.Default);
                return new
                {
                    key = f.Key,
                    title = f.Title,
                    description = f.Description,
                    kind = setting.Kind.ToString().ToLowerInvariant(),
                    choices = f.Key switch
                    {
                        TenantFeatures.PluginsDenied => plugins,
                        TenantFeatures.RenderModes => modes,
                        _ => null,
                    },
                    @default = setting.Kind == SettingKind.Bool
                        ? JsonSerializer.SerializeToElement(settings.Bool(f.Default))
                        : JsonSerializer.SerializeToElement(settings.List(f.Default)),
                    value = overrides.TryGetValue(f.Key, out var v) ? v : (JsonElement?)null,
                };
            }));
        })
            .RequireAuthorization()
            .AllowConsoleService(
                "the platform console's tenant page shows what the workspace may use; its API holds dcms.console and has "
                + "already checked the operator holds platform:tenants:read.")
            .NotForCli(ConsoleOnly);

        app.MapPut("/api/admin/tenants/{tenantId:guid}/features", async (
            Guid tenantId, Update body, ConsoleCaller console, TenancyDbContext db, ITenantFeatures features,
            PluginAvailability plugins, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var overrides = body.Overrides ?? [];
            foreach (var (key, value) in overrides)
            {
                if (TenantFeatures.Validate(key, value) is { } error) return Results.BadRequest(new { error });
            }
            if (await db.Tenants.IgnoreTenantFilter().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is not { } tenant)
            {
                return Results.NotFound();
            }

            var next = overrides.Count == 0 ? null : JsonSerializer.Serialize(overrides);
            audit.Declared?
                .Platform()
                .For("tenant", tenantId, tenant.Identifier)
                .With("from", tenant.FeaturesJson ?? "{}")
                .With("to", next ?? "{}");
            tenant.FeaturesJson = next;
            await db.SaveChangesAsync(ct);
            // Seen here at once, the other processes within a minute; its apps switched now.
            features.Evict(tenantId);
            var switched = await plugins.ReconcileAsync(tenantId, ct);
            return Results.Ok(new { appsSwitchedOff = switched.Count(c => !c.Enabled), appsSwitchedOn = switched.Count(c => c.Enabled) });
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantFeaturesChanged, "tenant")
            .AllowConsoleService(
                "the platform console sets what a workspace may use; its API holds dcms.console and has already checked "
                + "the operator holds platform:tenants:write.")
            .NotForCli(ConsoleOnly);

        return app;
    }
}
