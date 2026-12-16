using System.Security.Claims;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.PlatformApi.Settings;

/// <summary>
/// The plugin versions the platform has released (ADR 0047) and when each stops being supported:
/// the release's own date, or one an operator set instead (extend or shorten; null resets it).
/// </summary>
public static class PluginReleaseEndpoints
{
    public sealed record SupportUpdate(DateTimeOffset? EndsAt);

    public static IEndpointRouteBuilder MapPluginReleaseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/platform/plugins/releases");

        group.MapGet("", async (PlatformDbContext db, CancellationToken ct) =>
            Results.Ok(await db.PluginReleases.AsNoTracking()
                .OrderBy(r => r.PluginId).ThenByDescending(r => r.Major).ThenByDescending(r => r.Minor).ThenByDescending(r => r.Patch)
                .Select(r => new
                {
                    r.PluginId, r.Version, r.Major, r.Source, r.PublishedAt, r.PreviousSupportDays,
                    r.SupportEndsAt, r.SupportEndsOverride, r.OverriddenBy, r.OverriddenAt,
                })
                .ToListAsync(ct)))
            .RequirePlatformPermission(PlatformConsolePermissions.SettingsManage)
            .WithName("PlatformPluginReleases");

        group.MapPut("/{pluginId}/{version}/support", async (
            string pluginId, string version, SupportUpdate body, ClaimsPrincipal user, PlatformDbContext db,
            IAuditRecorder audit, TimeProvider clock, CancellationToken ct) =>
        {
            var release = await db.PluginReleases.FirstOrDefaultAsync(r => r.PluginId == pluginId && r.Version == version, ct);
            if (release is null) return Results.NotFound();
            var now = clock.GetUtcNow();
            if (body.EndsAt is { } endsAt && endsAt > now.AddYears(5))
            {
                return Results.BadRequest(new { error = "Choose a date within five years." });
            }
            var was = release.SupportEnds;
            release.SupportEndsOverride = body.EndsAt;
            release.OverriddenBy = body.EndsAt is null ? null : user.FindFirstValue("email") ?? user.FindFirstValue("sub");
            release.OverriddenAt = body.EndsAt is null ? null : now;
            audit.Declared?
                .Platform()
                .As(AuditCategory.Security, AuditSeverity.Warning)
                .For("plugin-release", $"{pluginId}@{version}", $"{pluginId} {version}")
                .With("from", was).With("to", release.SupportEnds);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
        .RequirePlatformPermission(PlatformConsolePermissions.SettingsManage)
        .WithName("PlatformPluginReleaseSupport")
        .WithAudit(AuditActions.PluginReleaseSupportChanged, "plugin-release");

        return app;
    }
}
