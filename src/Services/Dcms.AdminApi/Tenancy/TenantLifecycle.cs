using System.Linq.Expressions;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// What the owner's own routes and the platform console's both do to a workspace (ADR 0043), so
/// the two cannot drift: deleting (a scheduled purge), calling that off, and handing it to another
/// member. Each names its tenant: no ambient tenant is assumed.
/// </summary>
public static class TenantLifecycle
{
    /// <summary>
    /// Suspends the workspace now and leaves the purge to jobs-worker's <c>tenants.purge</c>, once
    /// the platform's grace period has passed. Null when there is no such workspace; a second call
    /// keeps the first date.
    /// </summary>
    public static async Task<Tenant?> ScheduleDeletionAsync(
        TenancyDbContext db, TenantStore store, IEventPublisher events, ILogger logger, Guid tenantId, CancellationToken ct)
    {
        var tenant = await db.Tenants.IgnoreTenantFilter().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
        if (tenant is null || tenant.DeletionScheduledAt is not null) return tenant;
        var wasActive = tenant.Status == TenantStatus.Active;
        tenant.DeletionScheduledAt = DateTimeOffset.UtcNow;
        tenant.Status = TenantStatus.Suspended;
        await db.SaveChangesAsync(ct);
        store.Evict(tenant);
        if (wasActive) await AnnounceAsync(events, logger, tenant, suspended: true, ct);
        return tenant;
    }

    /// <summary>Calls a scheduled deletion off. The workspace stays suspended: resuming is a separate act.</summary>
    public static async Task<Tenant?> RestoreAsync(TenancyDbContext db, TenantStore store, Guid tenantId, CancellationToken ct)
    {
        var tenant = await db.Tenants.IgnoreTenantFilter().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
        if (tenant?.DeletionScheduledAt is null) return tenant;
        tenant.DeletionScheduledAt = null;
        await db.SaveChangesAsync(ct);
        store.Evict(tenant);
        return tenant;
    }

    /// <summary>A suspension told to site-host and the rest; best-effort, as in the console's suspend.</summary>
    private static async Task AnnounceAsync(IEventPublisher events, ILogger logger, Tenant tenant, bool suspended, CancellationToken ct)
    {
        try
        {
            await events.PublishAsync(suspended ? Subjects.TenantSuspended : Subjects.TenantResumed,
                new TenantStatusChanged(Guid.NewGuid(), DateTimeOffset.UtcNow, tenant.TenantId, tenant.Identifier, suspended), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tenant {Slug} was suspended, but the event could not be published; site-host catches up within its route-cache TTL.", tenant.Identifier);
        }
    }

    public sealed record Transferred(Guid OwnerMembershipId, string OwnerEmail);

    /// <summary>
    /// Hands the workspace to the member <paramref name="target"/> matches. A transfer, not a
    /// co-ownership grant: the target gains the Owner role and every other member loses it, so
    /// afterwards there is exactly one owner. In the environment in force for the tenant (the
    /// request's, else production). Null when the target is not a member.
    /// </summary>
    public static async Task<Transferred?> TransferAsync(
        TenancyDbContext db, TenancyPermissionResolver permissions, IEventPublisher events, RepoAccessReconciler repoAccess,
        Guid tenantId, Expression<Func<TenantMembership, bool>> target, CancellationToken ct)
    {
        var environmentId = RlsScope.EnvironmentFor(tenantId) ?? tenantId;
        var ownerRole = await db.TenantRoles.IgnoreTenantFilter().FirstOrDefaultAsync(r =>
            r.TenantId == tenantId && r.EnvironmentId == environmentId && r.IsSystem && r.Name == TenantProvisioning.OwnerRole, ct)
            ?? throw new InvalidOperationException("This tenant has no Owner role.");

        var member = await db.Memberships.IgnoreTenantFilter().Include(m => m.Roles)
            .Where(m => m.TenantId == tenantId).FirstOrDefaultAsync(target, ct);
        if (member is null) return null;

        var current = await db.MemberRoles.IgnoreTenantFilter()
            .Where(mr => mr.TenantId == tenantId && mr.TenantRoleId == ownerRole.Id && mr.MembershipId != member.Id)
            .ToListAsync(ct);
        db.MemberRoles.RemoveRange(current);
        if (member.Roles.All(r => r.TenantRoleId != ownerRole.Id))
        {
            db.MemberRoles.Add(new MemberRole
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                EnvironmentId = ownerRole.EnvironmentId,
                MembershipId = member.Id,
                TenantRoleId = ownerRole.Id,
            });
        }
        await db.SaveChangesAsync(ct);

        // Everyone whose role set moved needs their cached permissions dropped and their git repo
        // access re-derived — the outgoing owner most of all, who may have lost push rights.
        var moved = current.Select(c => c.MembershipId).Append(member.Id).ToList();
        var affected = await db.Memberships.IgnoreTenantFilter()
            .Where(m => m.TenantId == tenantId && moved.Contains(m.Id))
            .Select(m => new { m.UserId, m.Email })
            .ToListAsync(ct);
        foreach (var m in affected)
        {
            await permissions.InvalidateAsync(tenantId, m.UserId, ct);
            await events.PublishAsync(Subjects.MembershipChanged,
                new MembershipChanged(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, m.UserId), ct);
            await repoAccess.ReconcileUserAsync(tenantId, m.UserId, m.Email, ct);
        }
        return new Transferred(member.Id, member.Email);
    }
}
