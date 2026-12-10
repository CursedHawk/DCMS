using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Dcms.Shared.Messaging.Email;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// A workspace's lifecycle from the platform console (ADR 0043): create, rename, transfer, delete
/// and restore. Named in the route, like suspend: an operator is not working inside the tenant.
/// platform-api has checked the operator's permission and delegates here (ADR 0003).
/// </summary>
public static class TenantConsoleLifecycleEndpoints
{
    private const string Why =
        "the platform console owns workspace lifecycle; its API holds dcms.console and has already "
        + "checked the operator's platform permission. ADR 0003 keeps the write here.";
    private const string NotCli = "A platform operator route, for the platform console: not a workspace operation.";

    /// <param name="Solutions">ADR 0045 S6: catalogue solutions it starts with, installed in production.</param>
    public sealed record CreateRequest(string? Slug, string? Name, string? OwnerEmail, List<Dcms.AdminApi.Environments.CatalogPick>? Solutions = null);
    public sealed record RenameRequest(string? Name);
    public sealed record TransferRequest(Guid UserId);

    public static IEndpointRouteBuilder MapTenantConsoleLifecycleEndpoints(this IEndpointRouteBuilder app)
    {
        // No members yet: the owner is invited, and becomes the owner by accepting. The console
        // has the email, not an account, and the account may not exist yet.
        app.MapPost("/api/admin/platform/tenants", async (
            CreateRequest body, ConsoleCaller console, TenancyDbContext db, TenantProvisioning provisioning,
            IAuditRecorder audit, IEmailQueue emailQueue, IConfiguration configuration, ILoggerFactory loggers,
            IPlatformSettings settings, Dcms.AdminApi.Environments.SolutionCatalog catalog, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var slug = body.Slug?.Trim().ToLowerInvariant();
            var email = body.OwnerEmail?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(slug) || !TenancyEndpoints.IsSlug(slug))
            {
                return Results.BadRequest(new { error = "The address name must be lowercase letters, digits and hyphens." });
            }
            if (string.IsNullOrEmpty(email) || !email.Contains('@'))
            {
                return Results.BadRequest(new { error = "The owner's email address is required." });
            }
            // Another workspace's environment may sign in under this name already (RealmNames).
            if (await db.Tenants.IgnoreTenantFilter().AnyAsync(t => t.Identifier == slug, ct) || await RealmNames.TakenAsync(db, slug, ct))
            {
                return Results.Conflict(new { error = "That address name is taken." });
            }

            var name = string.IsNullOrWhiteSpace(body.Name) ? slug : body.Name.Trim();
            // Enriched inside provisioning, before the save that writes the declared record.
            if (body.Solutions is { Count: > 0 } picks)
            {
                var offered = (await catalog.ListAsync(ct)).Select(e => (e.UniqueName, e.Version)).ToHashSet();
                if (picks.Count > 20 || picks.Any(p => !offered.Contains((p.Name, p.Version))))
                {
                    return Results.BadRequest(new { error = "Pick solutions the catalogue has, by name and version." });
                }
            }
            var tenant = await provisioning.CreateTenantAsync(slug, name, null, null, ct,
                t => audit.Declared?.Platform().For("tenant", t.TenantId, slug).With("ownerEmail", email).With("solutions", body.Solutions),
                body.Solutions);
            var tenantId = tenant.TenantId;
            using var rls = RlsScope.Tenant(tenantId);
            var ownerRole = await db.TenantRoles.IgnoreTenantFilter()
                .Where(r => r.TenantId == tenantId && r.IsSystem && r.Name == TenantProvisioning.OwnerRole)
                .Select(r => r.Id).FirstAsync(ct);
            var (invitation, token) = await InvitationEndpoints.IssueAsync(db, settings, tenantId, email, [ownerRole.ToString()], ct);
            var link = InvitationEndpoints.AcceptLink(configuration["Admin:PublicUrl"] ?? "http://localhost:5173", token);
            await InvitationEndpoints.SendAsync(emailQueue, loggers, db, invitation, link, null, null, ct);

            return Results.Created($"/api/admin/tenants/{tenantId}", new
            {
                tenantId, slug, name, ownerEmail = email, invitationLink = link, invitationExpiresAt = invitation.ExpiresAt,
            });
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantCreated, "tenant")
            .AllowConsoleService(Why)
            .NotForCli(NotCli);

        app.MapPatch("/api/admin/tenants/{tenantId:guid}", async (
            Guid tenantId, RenameRequest body, ConsoleCaller console, TenancyDbContext db, TenantStore store,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var name = body.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 200) return Results.BadRequest(new { error = "A name of 1 to 200 characters." });
            var tenant = await db.Tenants.IgnoreTenantFilter().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
            if (tenant is null) return Results.NotFound();
            audit.Declared?.Platform().For("tenant", tenantId, tenant.Identifier).With("from", tenant.Name).With("to", name);
            tenant.Name = name;
            await db.SaveChangesAsync(ct);
            store.Evict(tenant);
            return Results.Ok(new { name });
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantRenamed, "tenant")
            .AllowConsoleService(Why)
            .NotForCli(NotCli);

        app.MapPost("/api/admin/tenants/{tenantId:guid}/transfer", async (
            Guid tenantId, TransferRequest body, ConsoleCaller console, TenancyDbContext db,
            TenancyPermissionResolver permissions, IEventPublisher events, RepoAccessReconciler repoAccess,
            IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var tenant = await db.Tenants.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
            if (tenant is null) return Results.NotFound();
            audit.Declared?.Platform().For("tenant", tenantId, tenant.Identifier).With("to", body.UserId);
            using var rls = RlsScope.Tenant(tenantId);
            var moved = await TenantLifecycle.TransferAsync(db, permissions, events, repoAccess, tenantId, m => m.UserId == body.UserId, ct);
            return moved is null
                ? Results.BadRequest(new { error = "That person is not a member of this workspace." })
                : Results.Ok(new { ownerEmail = moved.OwnerEmail });
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantTransferred, "tenant")
            .AllowConsoleService(Why)
            .NotForCli(NotCli);

        app.MapPost("/api/admin/tenants/{tenantId:guid}/schedule-deletion", async (
            Guid tenantId, ConsoleCaller console, TenancyDbContext db, TenantStore store, IEventPublisher events,
            IPlatformSettings settings, IAuditRecorder audit, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var tenant = await TenantLifecycle.ScheduleDeletionAsync(db, store, events, loggers.CreateLogger("TenantLifecycle"), tenantId, ct);
            if (tenant is null) return Results.NotFound();
            var purgeAt = tenant.DeletionScheduledAt!.Value.AddDays(settings.Int(PlatformSettings.DeletionGraceDays));
            audit.Declared?.Platform().For("tenant", tenantId, tenant.Identifier).With("purgeAt", purgeAt);
            return Results.Ok(new { purgeAt });
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantDeletionScheduled, "tenant")
            .AllowConsoleService(Why)
            .NotForCli(NotCli);

        app.MapPost("/api/admin/tenants/{tenantId:guid}/restore", async (
            Guid tenantId, ConsoleCaller console, TenancyDbContext db, TenantStore store, IAuditRecorder audit, CancellationToken ct) =>
        {
            if (!console.Allowed) return Results.Forbid();
            var tenant = await TenantLifecycle.RestoreAsync(db, store, tenantId, ct);
            if (tenant is null) return Results.NotFound();
            audit.Declared?.Platform().For("tenant", tenantId, tenant.Identifier);
            return Results.NoContent();
        })
            .RequireAuthorization()
            .WithAudit(AuditActions.PlatformTenantRestored, "tenant")
            .AllowConsoleService(Why)
            .NotForCli(NotCli);

        return app;
    }
}
