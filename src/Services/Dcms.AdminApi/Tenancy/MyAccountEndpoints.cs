using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Ai;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;
using Dcms.Shared.Data.Rls;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// The caller's own membership of the platform, independent of any selected
/// tenant: which workspaces they belong to, and detaching from all of them ahead of
/// deleting their account.
///
/// Account deletion is split across two services on purpose. admin-api owns the
/// tenancy rules and every tenant-scoped row, so it decides whether detaching is
/// allowed and does the cleanup; identity owns the user record and refuses to
/// delete it while any membership remains (see Dcms.Identity's
/// <c>DELETE /account/api/me</c>). Neither writes the other's tables, and the
/// dangerous half — destroying the login — cannot run before the safe half.
///
/// All of these run without an ambient tenant, so query filters are bypassed and
/// tenant ids are matched explicitly.
/// </summary>
public static class MyAccountEndpoints
{
    public static IEndpointRouteBuilder MapMyAccountEndpoints(this IEndpointRouteBuilder app)
    {
        // Everything the account page needs to explain what stands between the user
        // and deleting their account.
        app.MapGet("/api/admin/me/account", async (
            CurrentUser me, TenancyDbContext db, CancellationToken ct) =>
        {
            // The caller's own rows in every tenant they belong to: keyed by user, not by any one
            // tenant, so platform scope (ADR 0015).
            using var rls = RlsScope.Platform();
            var userId = me.RequireUserId();
            var memberships = await LoadMembershipsAsync(db, userId, ct);
            return Results.Ok(new
            {
                workspaces = memberships.Select(m => new
                {
                    m.TenantId,
                    m.Slug,
                    m.Name,
                    m.IsOwner,
                    m.IsSoleOwner,
                }),
                // The one condition that blocks deletion. Everything else is cleanup.
                canDelete = memberships.All(m => !m.IsSoleOwner),
            });
        }).RequireAuthorization().AllowNonMemberTenant(AllowNonMemberTenantAttribute.SelfScoped)
          .Cli("account.summary", "Your workspaces, and whether anything stands in the way of deleting your account.", CliRisk.Read, humanOnly: true);

        // `dcms link` (ADR 0031): which tenant, environment and app a clone's git remote is, for
        // a member of that tenant. What they may do there is each later call's business.
        app.MapGet("/api/admin/me/repos", async (
            string remote, CurrentUser me, TenancyDbContext db, SitesDbContext sites, Dcms.Shared.Data.Cms.CmsDbContext cms,
            Dcms.AdminApi.Sites.Git.ForgejoClient forgejo, CancellationToken ct) =>
        {
            using var rls = RlsScope.Platform();
            var userId = me.RequireUserId();
            if (RepoNameOf(remote) is not { } name) return Results.BadRequest(new { error = "That is not a git remote." });
            // One repository serves every environment of an app (ADR 0044 GC3.5): production's binding
            // first, the rest by environment, so a link always lands in the same place.
            Task<Dcms.Shared.Data.Sites.RepoBinding?> Bound(string repo) => sites.RepoBindings.IgnoreTenantFilter().AsNoTracking()
                .Where(b => b.RepoFullName == repo).OrderBy(b => b.EnvironmentId == b.TenantId ? 0 : 1).ThenBy(b => b.EnvironmentId)
                .FirstOrDefaultAsync(ct);
            var binding = await Bound(name);
            // A clone made before the app was renamed still has the old address, which Forgejo redirects.
            if (binding is null && name.IndexOf('/') is > 0 and var slash
                && await forgejo.RenamedToAsync(name[..slash], name[(slash + 1)..], ct) is { } renamed)
            {
                binding = await Bound(renamed.FullName);
            }
            if (binding is null
                || !await db.Memberships.IgnoreTenantFilter().AnyAsync(m => m.UserId == userId && m.TenantId == binding.TenantId, ct))
            {
                return Results.NotFound(new { error = "No repository of yours has that remote." });
            }
            var tenantId = binding.TenantId.ToString();
            var tenant = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Identifier).FirstAsync(ct);
            var environment = await db.Environments.IgnoreTenantFilter().AsNoTracking()
                .Where(e => e.Id == binding.EnvironmentId).Select(e => e.Name).FirstAsync(ct);
            var app = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                .Where(i => i.Id == binding.InstanceId).Select(i => i.Slug).FirstAsync(ct);
            return Results.Ok(new { tenant, environment, app, plugin = binding.PluginId, repo = binding.RepoFullName, repoId = binding.Id });
        }).RequireAuthorization().AllowNonMemberTenant(AllowNonMemberTenantAttribute.SelfScoped)
          .Cli("me.repo-of-remote", "Which workspace, environment and app a git remote belongs to (dcms link).", CliRisk.Read);

        // Detach the account from the platform: leave every workspace and drop the
        // per-user rows that only exist because this user was working here. The login
        // itself is deleted afterwards by identity, which refuses until this has run.
        //
        // Idempotent: running it again on an already-detached account is a no-op, so a
        // client that fails between this call and identity's can simply retry both.
        app.MapDelete("/api/admin/me", async (
            CurrentUser me, TenancyDbContext db, SitesDbContext sites, AiDbContext ai,
            TenancyPermissionResolver permissions, IEventPublisher events,
            IAuditRecorder audit, AuditScope scope, CancellationToken ct) =>
        {
            // The caller's own rows in every tenant they belong to: keyed by user, not by any one
            // tenant, so platform scope (ADR 0015).
            using var rls = RlsScope.Platform();
            var userId = me.RequireUserId();
            var memberships = await LoadMembershipsAsync(db, userId, ct);

            var blocking = memberships.Where(m => m.IsSoleOwner).ToList();
            if (blocking.Count > 0)
            {
                return Results.Conflict(new
                {
                    error = "Transfer or delete the workspaces you own before deleting your account.",
                    workspaces = blocking.Select(m => new { m.TenantId, m.Slug, m.Name }),
                });
            }

            // Every statement below is set-based, and the departures span several tenants.
            // One record per tenant, because each tenant's log has to show its own member
            // leaving — a summary on the ambient tenant would put every workspace's departure
            // in whichever one happened to be selected in the browser.
            using var _ = scope.SuppressBulkCapture();

            foreach (var membership in memberships)
            {
                // Rechecked under the workspace's members lock: two Owners deleting their accounts
                // at once each saw the other above, and the workspace was left with none.
                await using (var exclusive = await db.Database.BeginExclusiveAsync($"members:{membership.TenantId}", ct))
                {
                    if (await LeavesNoOwnerAsync(db, membership, ct))
                    {
                        return Results.Conflict(new
                        {
                            error = "Transfer or delete the workspaces you own before deleting your account.",
                            workspaces = new[] { new { membership.TenantId, membership.Slug, membership.Name } },
                        });
                    }
                    await RemoveMembershipAsync(db, membership.MembershipId, ct);
                    await exclusive.CommitAsync(ct);
                }

                audit.Record(AuditActions.MemberLeft)
                    .InTenant(membership.TenantId)
                    .For("membership", membership.MembershipId, me.Email)
                    .About(userId)
                    .With("workspace", membership.Slug)
                    .With("reason", "account-deleted");
                await permissions.InvalidateAsync(membership.TenantId, userId, ct);
                await events.PublishAsync(Subjects.MembershipChanged,
                    new MembershipChanged(Guid.NewGuid(), DateTimeOffset.UtcNow, membership.TenantId, userId), ct);
            }

            // Pending invitations addressed to them are now dead letters.
            var email = me.Email;
            if (!string.IsNullOrWhiteSpace(email))
            {
                var normalized = email.Trim().ToLowerInvariant();
                await db.Invitations.IgnoreTenantFilter()
                    .Where(i => i.Email == normalized && i.AcceptedAt == null)
                    .ExecuteDeleteAsync(ct);
            }

            // Per-user leftovers in other schemas: unsaved IDE working copies and the
            // user's own AI provider settings (which hold an encrypted API key).
            var drafts = await sites.Drafts.IgnoreTenantFilter()
                .Where(d => d.UserId == userId).ExecuteDeleteAsync(ct);
            var aiSettings = await ai.UserSettings
                .Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
            // Their desktop agents' tokens go with them (ADR 0032).
            await db.AgentTokens.IgnoreTenantFilter().Where(t => t.UserId == userId).ExecuteDeleteAsync(ct);
            await db.MenuLayouts.IgnoreTenantFilter().Where(m => m.UserId == userId).ExecuteDeleteAsync(ct);

            // The platform-scope counterpart: the tenants each saw their own member go, but
            // nothing above says the account itself was taken apart.
            audit.Declare(AuditActions.AccountDetached)
                .Platform()
                .About(userId)
                .As(AuditCategory.Auth, AuditSeverity.Notice)
                .With("workspaces_left", memberships.Count)
                .With("drafts_deleted", drafts)
                .With("ai_settings_deleted", aiSettings);

            return Results.Ok(new
            {
                workspacesLeft = memberships.Count,
                draftsDeleted = drafts,
                aiSettingsDeleted = aiSettings,
            });
        }).RequireAuthorization()
          .AllowNonMemberTenant(AllowNonMemberTenantAttribute.SelfScoped)
          .WithAudit(AuditActions.AccountDetached, category: AuditCategory.Auth)
          .Cli("account.detach", "Leaves every workspace, ahead of deleting your account.", CliRisk.Dangerous, humanOnly: true);

        return app;
    }

    private sealed record MembershipView(
        Guid MembershipId, Guid TenantId, string Slug, string Name, bool IsOwner, bool IsSoleOwner);

    /// <summary>
    /// The caller's memberships with the ownership facts the delete rule needs.
    /// "Sole owner" is computed per tenant rather than trusted from a flag, because it
    /// is the single condition that can leave a workspace unreachable.
    /// </summary>
    /// <summary>
    /// <c>org/repo</c> out of a remote as git prints it: https (with or without credentials),
    /// ssh://, or scp-like <c>git@host:org/repo.git</c>.
    /// </summary>
    public static string? RepoNameOf(string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote)) return null;
        var path = remote.Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "ssh") path = uri.AbsolutePath;
        else if (path.IndexOf(':') is var colon and > 0) path = path[(colon + 1)..];
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var repo = parts[^1].EndsWith(".git", StringComparison.Ordinal) ? parts[^1][..^4] : parts[^1];
        return repo.Length == 0 ? null : $"{parts[^2]}/{repo}";
    }

    private static async Task<List<MembershipView>> LoadMembershipsAsync(
        TenancyDbContext db, Guid userId, CancellationToken ct)
    {
        var mine = await db.Memberships.IgnoreTenantFilter()
            .Where(m => m.UserId == userId)
            .Select(m => new
            {
                m.Id,
                m.TenantId,
                IsOwner = m.Roles.Any(r => r.Role!.IsSystem && r.Role.Name == TenantProvisioning.OwnerRole),
            })
            .ToListAsync(ct);
        if (mine.Count == 0)
        {
            return [];
        }

        var tenantIds = mine.Select(m => m.TenantId).ToList();
        var ownerCounts = await db.Memberships.IgnoreTenantFilter()
            .Where(m => tenantIds.Contains(m.TenantId)
                        && m.Roles.Any(r => r.Role!.IsSystem && r.Role.Name == TenantProvisioning.OwnerRole))
            .GroupBy(m => m.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var keys = tenantIds.Select(id => id.ToString()).ToList();
        var tenants = await db.Tenants
            .Where(t => keys.Contains(t.Id))
            .ToDictionaryAsync(t => t.TenantId, ct);

        return mine
            .Where(m => tenants.ContainsKey(m.TenantId))
            .Select(m => new MembershipView(
                m.Id,
                m.TenantId,
                tenants[m.TenantId].Identifier,
                tenants[m.TenantId].Name ?? tenants[m.TenantId].Identifier,
                m.IsOwner,
                m.IsOwner && ownerCounts.GetValueOrDefault(m.TenantId) <= 1))
            .ToList();
    }

    /// <summary>Whether removing this membership now would leave its workspace with no Owner. Read
    /// fresh, not from the list above: Owner may have been granted to them since.</summary>
    private static async Task<bool> LeavesNoOwnerAsync(TenancyDbContext db, MembershipView membership, CancellationToken ct)
    {
        var owners = db.Memberships.IgnoreTenantFilter().Where(m => m.TenantId == membership.TenantId
            && m.Roles.Any(r => r.Role!.IsSystem && r.Role.Name == TenantProvisioning.OwnerRole));
        return await owners.AnyAsync(m => m.Id == membership.MembershipId, ct)
            && !await owners.AnyAsync(m => m.Id != membership.MembershipId, ct);
    }

    /// <summary>
    /// Deletes a membership and its role assignments. Role rows go first: they are a
    /// separate table with no cascade configured, so removing the membership alone
    /// would strand them.
    /// </summary>
    private static async Task RemoveMembershipAsync(TenancyDbContext db, Guid membershipId, CancellationToken ct)
    {
        await db.MemberRoles.IgnoreTenantFilter()
            .Where(r => r.MembershipId == membershipId).ExecuteDeleteAsync(ct);
        await db.Memberships.IgnoreTenantFilter()
            .Where(m => m.Id == membershipId).ExecuteDeleteAsync(ct);
    }
}
