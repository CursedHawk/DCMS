using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// Creates a tenant with its system roles and an owner membership, then emits
/// the tenant.created and membership.changed events. All rows are stamped with
/// the new tenant id explicitly since there is no ambient tenant yet.
/// </summary>
public sealed class TenantProvisioning(
    TenancyDbContext db, TenantStore store, IEventPublisher events, AuditScope audit, IPluginCatalog plugins,
    ConfigRepository configRepository, IJobQueue jobs)
{
    public const string OwnerRole = "Owner";
    public const string MemberRoleName = "Member";

    /// <param name="shape">Sets anything else on the new row before it is saved -- an
    /// environment's workspace fields (ADR 0026).</param>
    /// <param name="solutions">ADR 0045 S6: catalogue solutions the workspace starts with, installed
    /// in production by the job that puts its configuration in git.</param>
    public async Task<Tenant> CreateTenantAsync(
        string slug, string? name, Guid? ownerUserId, string? ownerEmail, CancellationToken ct,
        Action<Tenant>? shape = null, List<CatalogPick>? solutions = null)
    {
        var tenant = new Tenant
        {
            Id = Guid.NewGuid().ToString(),
            Identifier = slug,
            Name = name ?? slug,
            Status = TenantStatus.Active,
        };
        shape?.Invoke(tenant);
        var tenantId = tenant.TenantId;
        db.Tenants.Add(tenant);

        // Point the audit scope at the tenant being created, before the SaveChangesAsync below
        // sweeps the buffered entry into the same commit.
        //
        // There is no ambient tenant on this path and there cannot be: the caller is a platform
        // SuperAdmin, there is no tenant header, and the tenant did not exist a moment ago. So
        // the record would fall through to Guid.Empty and the new tenant's log would open empty
        // -- an audit history unable to account for its own origin, which is the one entry it
        // should always have. It has to be set here rather than in the endpoint: the entry is
        // completed by the save inside this method, so by the time the caller sees the tenant
        // the row is already written.
        audit.TenantId = tenantId;

        // Owner: every platform and plugin permission. Member: a read-only starter set.
        // Its production environment (ADR 0028), whose id is the tenant's.
        db.Environments.Add(new TenantEnvironment { Id = tenantId, TenantId = tenantId, Name = TenantEnvironment.Production });
        // Its main lane (ADR 0046), whose id is the tenant's as production's is.
        db.EnvironmentLanes.Add(new EnvironmentLane { Id = tenantId, TenantId = tenantId, Name = "Main", Color = EnvironmentLane.Colors[0] });

        var ownerRole = NewRole(tenantId, OwnerRole, OwnerPermissionBackfill.OwnerPermissions(plugins, []));
        var memberRole = NewRole(tenantId, MemberRoleName,
            [PlatformPermissions.MediaRead, PlatformPermissions.AnalyticsRead]);
        db.TenantRoles.AddRange(ownerRole, memberRole);

        // No owner: the platform console creates a workspace and invites its owner (ADR 0043).
        if (ownerUserId is { } owner)
        {
            var membership = new TenantMembership
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = owner,
                Email = ownerEmail ?? "unknown",
            };
            membership.Roles.Add(new MemberRole
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                MembershipId = membership.Id,
                TenantRoleId = ownerRole.Id,
            });
            db.Memberships.Add(membership);
        }

        // As the new tenant, for the database's benefit (ADR 0015). The caller is a SuperAdmin
        // with no ambient tenant, so the row-security policy would refuse every row above --
        // and the right widening is to exactly this tenant, not to all of them.
        using (RlsScope.Tenant(tenantId))
        {
            await db.SaveChangesAsync(ct);
        }
        // A tenant deleted under this slug in the last 30 s may still be cached (TenantStore).
        store.Evict(tenant);

        await events.PublishAsync(Subjects.TenantCreated,
            new TenantCreated(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, slug, tenant.Name!), ct);
        if (ownerUserId is { } added)
        {
            await events.PublishAsync(Subjects.MembershipChanged,
                new MembershipChanged(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, added), ct);
        }

        // ADR 0044 GC2.6: a workspace's configuration lives in git from the start. The conversion is
        // a job (it talks to Forgejo); the 15-minute pointer check converts one this did not reach.
        if (configRepository.Enabled)
        {
            await jobs.EnqueueAsync(new JobSpec(
                EnvironmentJobKinds.GitConvert, tenantId, new EnvironmentGitConvertPayload(ownerUserId, solutions),
                "jobs.kinds.environmentGitConvert.title",
                RequiredPermission: PlatformPermissions.EnvironmentsManage, MaxAttempts: 3,
                LinkPath: "/settings/environments"), ct);
        }
        return tenant;
    }

    private static TenantRole NewRole(Guid tenantId, string name, IReadOnlyList<string> permissions)
    {
        var role = new TenantRole
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            IsSystem = true,
        };
        foreach (var permission in permissions)
        {
            role.Permissions.Add(new TenantRolePermission
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                TenantRoleId = role.Id,
                Permission = permission,
            });
        }
        return role;
    }
}
