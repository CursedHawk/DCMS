using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// A tenant's limits for the platform console (ADR 0042): every limit of
/// <see cref="TenantLimits"/> with its default, range, the tenant's override and, where it is
/// exact, what the tenant uses now; and the whole set of overrides replaced at once.
/// </summary>
public static class TenantLimitEndpoints
{
    public sealed record Update(Dictionary<string, long?> Overrides);

    private const string ConsoleOnly = "A platform operator route, for the platform console: not a workspace operation.";

    public static IEndpointRouteBuilder MapTenantLimitEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/tenants/{tenantId:guid}/limits", async (
            Guid tenantId, ConsoleCaller console, TenancyDbContext db, SitesDbContext sites,
            EnvironmentStore environments, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            if (await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is not { } tenant)
            {
                return Results.NotFound();
            }
            var overrides = TenantLimits.Parse(tenant.LimitsJson);

            // rls: platform -- one tenant's members and sites in every environment, named by tenant.
            using var rls = RlsScope.Platform();
            var used = new Dictionary<string, long>
            {
                [TenantLimits.Environments] = (await environments.ListAsync(tenantId, ct)).Count,
                [TenantLimits.Members] = await db.Memberships.IgnoreTenantFilter().CountAsync(m => m.TenantId == tenantId, ct),
                // Per environment: the fullest one is what meets the limit first.
                [TenantLimits.Sites] = await sites.Sites.IgnoreTenantFilter().Where(s => s.TenantId == tenantId)
                    .GroupBy(s => s.EnvironmentId).Select(g => (long?)g.Count()).MaxAsync(ct) ?? 0,
            };
            return Results.Ok(TenantLimits.All.Select(l => new
            {
                key = l.Key,
                group = l.Group,
                title = l.Title,
                description = l.Description,
                unit = l.Unit,
                @default = l.Default,
                min = l.Min,
                max = l.Max,
                value = overrides.TryGetValue(l.Key, out var v) ? v : (long?)null,
                used = used.TryGetValue(l.Key, out var u) ? u : (long?)null,
            }));
        })
            .RequireAuthorization()
            .AllowConsoleService(
                "the platform console's tenant page shows the tenant's limits; its API holds dcms.console and has "
                + "already checked the operator holds platform:tenants:read.")
            .NotForCli(ConsoleOnly);

        app.MapPut("/api/admin/tenants/{tenantId:guid}/limits", async (
            Guid tenantId, Update body, ConsoleCaller console, TenancyDbContext db, TenantLimitsReader limits,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var overrides = body.Overrides ?? [];
            if (TenantLimits.Validate(overrides) is { } error) return Results.BadRequest(new { error });
            if (await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct) is not { } tenant)
            {
                return Results.NotFound();
            }

            var next = TenantLimits.Serialize(overrides);
            audit.Declared?
                .Platform()
                .For("tenant", tenantId, tenant.Identifier)
                .With("from", tenant.LimitsJson ?? "{}")
                .With("to", next ?? "{}");
            tenant.LimitsJson = next;
            await db.SaveChangesAsync(ct);
            // Seen here at once; the other processes within a minute (TenantLimitsReader).
            limits.Evict(tenantId);
            return Results.NoContent();
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantLimitsChanged, "tenant")
            .AllowConsoleService(
                "the platform console sets a tenant's limits; its API holds dcms.console and has already checked "
                + "the operator holds platform:tenants:write.")
            .NotForCli(ConsoleOnly);

        return app;
    }
}
