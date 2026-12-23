using Dcms.Shared.Audit;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// Keeps a user's Forgejo repo access in step with their DCMS per-site repo
/// permissions (<c>repo:{siteId}:read|write</c>). For each Mode B site repo it
/// grants/updates/removes the user as a collaborator to match their effective
/// permissions. Idempotent and best-effort — a Forgejo failure logs and returns
/// (the next git open self-heals), never breaking the caller's request.
///
/// The user's Forgejo username is resolved from their email via the Forgejo API,
/// so there is no cross-service coupling to Identity's schema; if the account
/// hasn't been provisioned yet (user never logged in since credential sync), the
/// grant is skipped and re-applied on a later reconcile.
/// </summary>
public sealed class RepoAccessReconciler(
    ForgejoClient forgejo,
    SiteGitService git,
    TenancyPermissionResolver permissions,
    SitesDbContext sites,
    Dcms.Shared.Data.Tenancy.TenancyDbContext tenancy,
    IAuditRecorder audit,
    IConfiguration configuration,
    ILogger<RepoAccessReconciler> logger)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> Turns = new();

    /// <summary>
    /// One change of a workspace's repository access at a time, across replicas: what somebody may do is
    /// read and then written into lists shared by everybody, so two at once could put back a push right
    /// that was just taken away. In this process they queue before taking a connection, not on one each.
    /// </summary>
    public async Task<IAsyncDisposable> ExclusiveAsync(Guid tenantId, CancellationToken ct)
    {
        var turn = Turns.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            var key = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"repo-access:{tenantId}")));
            return new Turn(turn, await Dcms.Shared.Data.PostgresAdvisoryLock.AcquireAsync(
                configuration.GetConnectionString("Postgres")!, key, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, ct));
        }
        catch
        {
            turn.Release();
            throw;
        }
    }

    private sealed class Turn(SemaphoreSlim turn, IAsyncDisposable held) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await held.DisposeAsync(); }
            finally { turn.Release(); }
        }
    }

    /// <summary>The organization team that lists a workspace to its people; it opens no repository itself.</summary>
    public const string MembersTeam = "Members";

    /// <summary>Reconcile the user's access to every site and plugin repository in the tenant.</summary>
    public async Task ReconcileUserAsync(
        Guid tenantId, Guid userId, string email, CancellationToken ct, bool isSuperAdmin = false)
    {
        if (!git.Enabled) return;
        try
        {
            await using var exclusive = await ExclusiveAsync(tenantId, ct);
            List<string> repos;
            // rls: platform -- the names of this tenant's site and plugin repositories, in every environment.
            using (RlsScope.Platform())
            {
                repos = await sites.Sites.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.TenantId == tenantId && s.GitRepoFullName != null).Select(s => s.GitRepoFullName!)
                    .Concat(sites.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.TenantId == tenantId).Select(b => b.RepoFullName))
                    .Distinct().ToListAsync(ct);
            }
            Dcms.Shared.Data.Tenancy.Tenant? workspace;
            List<Dcms.Shared.Data.Tenancy.TenantEnvironment> environments;
            var configRepos = new List<(string Repo, List<Dcms.Shared.Data.Tenancy.TenantEnvironment> Environments)>();
            using (RlsScope.Tenant(tenantId))
            {
                workspace = await tenancy.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId.ToString(), ct);
                environments = await tenancy.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
                // ADR 0048: each lane's repository holds that lane's environments; one with none yet
                // keeps them in the workspace's. Solutions' (ADR 0045) hold any environment's.
                var lanes = await tenancy.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking()
                    .Where(l => l.TenantId == tenantId && l.RepoFullName != null).ToListAsync(ct);
                foreach (var lane in lanes.Where(l => l.RepoFullName != workspace?.ConfigRepoFullName))
                {
                    configRepos.Add((lane.RepoFullName!, environments.Where(e => e.Lane == lane.Id).ToList()));
                }
                if (workspace?.ConfigRepoFullName is { } main)
                {
                    var own = lanes.Where(l => l.RepoFullName != main).Select(l => l.Id).ToHashSet();
                    configRepos.Insert(0, (main, environments.Where(e => !own.Contains(e.Lane)).ToList()));
                }
                foreach (var solution in await tenancy.Solutions.IgnoreTenantFilter().AsNoTracking()
                             .Where(s => s.TenantId == tenantId && s.RepoFullName != null).Select(s => s.RepoFullName!).ToListAsync(ct))
                {
                    configRepos.Add((solution, environments));
                }
            }
            if (repos.Count == 0 && configRepos.Count == 0) return;

            var username = await forgejo.FindUsernameByEmailAsync(email, ct);
            if (username is null) return; // not provisioned yet; reconcile later

            var held = new Dictionary<Guid, IReadOnlySet<string>>();
            // Per organization: whether the user may reach any of its repositories, and whether that is
            // known (a repository that failed might have been the one).
            var orgs = new Dictionary<string, (bool Any, bool Failed)>();
            async Task Each(string repo, Func<Task<string?>> apply)
            {
                var org = SplitRepo(repo).Org;
                var (any, failed) = orgs.GetValueOrDefault(org);
                string? access = null;
                var ok = await EachAsync(tenantId, userId, repo, async () => access = await apply());
                orgs[org] = (any || access is not null, failed || !ok);
            }
            // Each repository on its own: one Forgejo failure must not leave access the user was just
            // denied on every repository after it. The configuration repository first.
            foreach (var (config, holds) in configRepos)
            {
                await Each(config, () => ApplyConfigRepoAsync(tenantId, userId, config, holds, username, isSuperAdmin, held, ct));
            }
            foreach (var repo in repos)
            {
                await Each(repo, () => ApplyRepoAsync(tenantId, userId, repo, username, isSuperAdmin, held, ct));
            }
            // The organization is listed to whoever may reach one of its repositories. Kept on a failure:
            // the next reconcile decides.
            foreach (var (org, (any, failed)) in orgs)
            {
                if (any || !failed)
                    await EachAsync(tenantId, userId, org, () => forgejo.SetTeamMemberAsync(org, MembersTeam, username, any, ct));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Repo-access reconcile (all sites) failed for user {UserId} in tenant {TenantId}.", userId, tenantId);

            // The permission change committed; the git access did not follow. Best-effort is
            // the right behaviour — a Forgejo outage must not fail the caller's request — but
            // silence is not: this is someone keeping push rights they were just denied, and
            // the next reconcile might be days away.
            audit.Record(AuditActions.GitAccessReconcileFailed)
                .InTenant(tenantId)
                .About(userId)
                .For("tenant", tenantId)
                .As(AuditCategory.Security, AuditSeverity.Warning)
                .Failed(ex.Message);
        }
    }

    /// <summary>Every member of the workspace reconciled: a repository was just made (a conversion, a lane's own, ADR 0048).</summary>
    public async Task ReconcileMembersAsync(Guid tenantId, CancellationToken ct)
    {
        List<(Guid UserId, string Email)> members;
        using (RlsScope.Tenant(tenantId))
        {
            // A job has no tenant of its own: the filter would leave nobody (RLS still scopes it).
            members = (await tenancy.Memberships.IgnoreTenantFilter().AsNoTracking().Where(m => m.TenantId == tenantId)
                .Select(m => new { m.UserId, m.Email }).ToListAsync(ct)).Select(m => (m.UserId, m.Email)).ToList();
        }
        foreach (var (userId, email) in members)
        {
            await ReconcileUserAsync(tenantId, userId, email, ct);
        }
    }

    /// <summary>
    /// Takes git access from whoever still has it and is no member any more. The members team keeps a
    /// person whose removal failed, and with the membership gone nothing else would ever look at them.
    /// </summary>
    public async Task ReconcileLeaversAsync(Guid tenantId, string tenantSlug, CancellationToken ct)
    {
        if (!git.Enabled) return;
        // The team first: who joins in between is then not taken for a leaver.
        var team = await forgejo.TeamEmailsAsync(git.OrgFor(tenantSlug), MembersTeam, ct);
        List<string> members;
        using (RlsScope.Tenant(tenantId))
        {
            members = await tenancy.Memberships.IgnoreTenantFilter().AsNoTracking().Where(m => m.TenantId == tenantId).Select(m => m.Email).ToListAsync(ct);
        }
        foreach (var email in team.Except(members, StringComparer.OrdinalIgnoreCase))
        {
            await ReconcileUserAsync(tenantId, Guid.Empty, email, ct); // nobody's id: no permissions
        }
    }

    /// <summary>
    /// Every member's access to <paramref name="repoFullName"/>, a site or app repository just made:
    /// it opens to the people who may edit it now, not at the next hourly sweep.
    /// </summary>
    public async Task ReconcileRepoAsync(Guid tenantId, string repoFullName, CancellationToken ct)
    {
        if (!git.Enabled) return;
        List<(Guid UserId, string Email)> members;
        using (RlsScope.Tenant(tenantId))
        {
            // A job has no tenant of its own: the filter would leave nobody (RLS still scopes it).
            members = (await tenancy.Memberships.IgnoreTenantFilter().AsNoTracking().Where(m => m.TenantId == tenantId)
                .Select(m => new { m.UserId, m.Email }).ToListAsync(ct)).Select(m => (m.UserId, m.Email)).ToList();
        }
        foreach (var (userId, email) in members)
        {
            await EachAsync(tenantId, userId, repoFullName, async () =>
            {
                await using var exclusive = await ExclusiveAsync(tenantId, ct);
                if (await forgejo.FindUsernameByEmailAsync(email, ct) is { } username)
                {
                    await ApplyRepoAsync(tenantId, userId, repoFullName, username, false, [], ct);
                }
            });
        }
    }

    /// <summary>Reconcile the user's access to a single site's repo (self-heal on git open).</summary>
    public async Task ReconcileUserSiteAsync(
        Guid tenantId, Guid userId, string email, Site site, CancellationToken ct, bool isSuperAdmin = false)
    {
        if (!git.Enabled || !site.RenderMode.IsGitBacked() || site.GitRepoFullName is null) return;
        try
        {
            var username = await forgejo.FindUsernameByEmailAsync(email, ct);
            if (username is null) return;
            await using var exclusive = await ExclusiveAsync(tenantId, ct);
            await ApplyRepoAsync(tenantId, userId, site.GitRepoFullName, username, isSuperAdmin, [], ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Repo-access reconcile failed for user {UserId} on site {SiteId}.", userId, site.Id);
        }
    }

    /// <summary>Reconcile the user's access to one plugin repository (self-heal when its git panel opens).</summary>
    public async Task ReconcileUserBindingAsync(
        Guid tenantId, Guid userId, string email, RepoBinding binding, CancellationToken ct, bool isSuperAdmin = false)
    {
        if (!git.Enabled) return;
        try
        {
            var username = await forgejo.FindUsernameByEmailAsync(email, ct);
            if (username is null) return;
            await using var exclusive = await ExclusiveAsync(tenantId, ct);
            await ApplyRepoAsync(tenantId, userId, binding.RepoFullName, username, isSuperAdmin, [], ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Repo-access reconcile failed for user {UserId} on repository {Repo}.", userId, binding.RepoFullName);
        }
    }

    /// <summary>
    /// One repository: the best access the user's permissions give them in any environment that uses
    /// it (ADR 0044: environments share one repository per site and app). Safe because every branch
    /// an environment builds or publishes from in a shared repository takes pushes from the platform
    /// only: write there moves nothing live. A site one environment has to itself takes pushes to its
    /// release from those who may publish. A plugin repository's release is locked before anyone gets write.
    /// </summary>
    private async Task<string?> ApplyRepoAsync(Guid tenantId, Guid userId, string repoFullName, string username, bool isSuperAdmin,
        Dictionary<Guid, IReadOnlySet<string>> held, CancellationToken ct)
    {
        List<(Guid Id, Guid EnvironmentId, string Release)> siteRows;
        List<string> siteKeys;
        List<RepoBinding> bindingRows;
        List<string> publishing;
        // rls: platform -- the rows of this tenant that use this one repository, in each environment.
        using (RlsScope.Platform())
        {
            var rows = await sites.Sites.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.TenantId == tenantId && s.GitRepoFullName == repoFullName)
                .Select(s => new { s.Id, s.EnvironmentId, s.GitReleaseBranch, s.EnvironmentKey }).ToListAsync(ct);
            siteRows = rows.Select(s => (s.Id, s.EnvironmentId, s.GitReleaseBranch)).ToList();
            siteKeys = rows.Select(s => s.EnvironmentKey ?? s.Id.ToString()).ToList();
            bindingRows = await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.RepoFullName == repoFullName).ToListAsync(ct);
            var siteIds = siteRows.Select(s => s.Id).ToList();
            publishing = await sites.PublishBranches.IgnoreQueryFilters().AsNoTracking()
                .Where(p => siteIds.Contains(p.SiteId)).Select(p => p.Branch).ToListAsync(ct);
        }
        var shared = siteRows.Select(s => s.EnvironmentId).Concat(bindingRows.Select(b => b.EnvironmentId)).Distinct().Count() > 1;
        async Task<IReadOnlySet<string>> Held(Guid environmentId)
        {
            if (held.TryGetValue(environmentId, out var found)) return found;
            using (RlsScope.Environment(tenantId, environmentId))
            {
                return held[environmentId] = await permissions.GetPermissionsAsync(tenantId, userId, ct);
            }
        }
        string? desired = null;
        foreach (var (siteId, environmentId, _) in siteRows)
        {
            desired = Best(desired, SiteAccess(siteId, await Held(environmentId), isSuperAdmin));
        }
        foreach (var binding in bindingRows)
        {
            desired = Best(desired, AccessFor(binding, await Held(binding.EnvironmentId), isSuperAdmin));
        }

        var (org, repo) = SplitRepo(repoFullName);
        var pushes = new List<(string Rule, bool Allowed)>();
        if (desired == "write")
        {
            // No one's write without the lock: a push to a plugin's release builds, which only publish may cause.
            foreach (var binding in bindingRows) await git.LockReleaseAsync(binding.RepoFullName, locked: true, ct, binding.ReleaseBranch);
            // Shared by environments, write reaches every environment's live branches: they take pushes
            // from the platform only, locked before the grant (a failed lock throws, and nothing is granted).
            if (shared)
            {
                foreach (var branch in siteRows.Select(s => s.Release).Concat(publishing).Distinct())
                {
                    await git.LockReleaseAsync(repoFullName, locked: true, ct, branch);
                }
            }
            else
            {
                // One environment's own: a push to release is live, so it takes the right to publish, as in the
                // console; nobody's where deployments bring the code. Its other publishing branches take
                // any editor's push (docs/publishing-branches.md).
                foreach (var ((_, environmentId, release), key) in siteRows.Zip(siteKeys))
                {
                    var may = isSuperAdmin || (await Held(environmentId)).Contains(PlatformPermissions.SitePublish);
                    using (RlsScope.Environment(tenantId, environmentId))
                    {
                        may = may && !await Dcms.Shared.Data.Tenancy.EnvironmentPolicies.IsManagedAsync(tenancy, tenantId, environmentId, "sites", key, ct);
                    }
                    pushes.Add((release, may));
                }
            }
        }
        // ADR 0045: write is repository-wide, but each environment's branches take pushes from its own
        // writers only. Every rule exists, without this user where they may not push, before the grant,
        // so a new writer never reaches another environment's branches; they are added where they may
        // after it, because Forgejo drops from an allow-list whoever cannot write yet.
        if (shared) pushes.AddRange(await NamespacesAsync(tenantId, siteRows, bindingRows, Held, isSuperAdmin, ct));
        foreach (var (rule, _) in pushes.Where(n => !n.Allowed))
        {
            await forgejo.AllowPushAsync(org, repo, rule, username, allowed: false, ct);
        }
        if (desired is not null)
            await forgejo.AddCollaboratorAsync(org, repo, username, desired, ct);
        else
            await forgejo.RemoveCollaboratorAsync(org, repo, username, ct);
        foreach (var (rule, _) in pushes.Where(n => n.Allowed))
        {
            await forgejo.AllowPushAsync(org, repo, rule, username, allowed: true, ct);
        }
        return desired;
    }

    /// <summary>Each branch namespace of a shared repository (ADR 0045), and whether the user may push there: write in that environment.</summary>
    private async Task<List<(string Rule, bool Allowed)>> NamespacesAsync(
        Guid tenantId, List<(Guid Id, Guid EnvironmentId, string Release)> siteRows, List<RepoBinding> bindingRows,
        Func<Guid, Task<IReadOnlySet<string>>> held, bool isSuperAdmin, CancellationToken ct)
    {
        Dictionary<Guid, Dcms.Shared.Data.Tenancy.TenantEnvironment> environments;
        // rls: platform -- the names of this tenant's environments, which name the branch namespaces.
        using (RlsScope.Platform())
        {
            environments = await tenancy.Environments.IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.TenantId == tenantId).ToDictionaryAsync(e => e.Id, ct);
        }
        var result = new List<(string, bool)>();
        foreach (var environmentId in siteRows.Select(s => s.EnvironmentId).Concat(bindingRows.Select(b => b.EnvironmentId)).Distinct())
        {
            if (!environments.TryGetValue(environmentId, out var environment)) continue;
            var perms = await held(environmentId);
            string? here = null;
            foreach (var (siteId, _, _) in siteRows.Where(s => s.EnvironmentId == environmentId)) here = Best(here, SiteAccess(siteId, perms, isSuperAdmin));
            foreach (var binding in bindingRows.Where(b => b.EnvironmentId == environmentId)) here = Best(here, AccessFor(binding, perms, isSuperAdmin));
            result.AddRange(SharedRepoBranches.Namespaces(environment).Select(rule => (rule, here == "write")));
        }
        return result;
    }

    /// <summary>
    /// The workspace's configuration repository (ADR 0044 GC4.2): read for whoever works with
    /// environments, write for <see cref="PlatformPermissions.EnvironmentsCommit"/> -- the best the
    /// user holds in any environment, as for code. Every environment's branch takes pushes from the
    /// platform only, locked before the grant: a pushed branch reaches an environment only through
    /// a deployment, by someone who may deploy there.
    /// </summary>
    private async Task<string?> ApplyConfigRepoAsync(Guid tenantId, Guid userId, string repoFullName,
        List<Dcms.Shared.Data.Tenancy.TenantEnvironment> environments, string username, bool isSuperAdmin,
        Dictionary<Guid, IReadOnlySet<string>> held, CancellationToken ct)
    {
        string? desired = isSuperAdmin ? "write" : null;
        foreach (var environment in environments)
        {
            if (!held.TryGetValue(environment.Id, out var perms))
            {
                using (RlsScope.Environment(tenantId, environment.Id))
                {
                    held[environment.Id] = perms = await permissions.GetPermissionsAsync(tenantId, userId, ct);
                }
            }
            desired = Best(desired,
                perms.Contains(PlatformPermissions.EnvironmentsCommit) ? "write"
                : perms.Contains(PlatformPermissions.EnvironmentsManage) || perms.Contains(PlatformPermissions.EnvironmentsPromote) ? "read"
                : null);
        }
        var (org, repo) = SplitRepo(repoFullName);
        if (desired == "write")
        {
            foreach (var environment in environments)
            {
                await forgejo.ProtectBranchAsync(org, repo, environment.BranchName, on: true, ct);
            }
        }
        if (desired is not null)
            await forgejo.AddCollaboratorAsync(org, repo, username, desired, ct);
        else
            await forgejo.RemoveCollaboratorAsync(org, repo, username, ct);
        return desired;
    }

    private async Task<bool> EachAsync(Guid tenantId, Guid userId, string repo, Func<Task> apply)
    {
        try
        {
            await apply();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Repo-access reconcile failed for user {UserId} on {Repo}.", userId, repo);
            audit.Record(AuditActions.GitAccessReconcileFailed)
                .InTenant(tenantId)
                .About(userId)
                .For("repository", repo)
                .As(AuditCategory.Security, AuditSeverity.Warning)
                .Failed(ex.Message);
            return false;
        }
    }

    private static string? Best(string? a, string? b) => a == "write" || b == "write" ? "write" : a ?? b;

    /// <summary>
    /// What a user may do with a plugin repository from their own git: what its binding's
    /// permissions give them, or read with the workspace's <see cref="PlatformPermissions.CodeRead"/>.
    /// </summary>
    public static string? AccessFor(RepoBinding binding, IReadOnlySet<string> held, bool isSuperAdmin) =>
        isSuperAdmin || held.Contains(binding.EditPermission) ? "write"
        : held.Contains(binding.ReadPermission) || held.Contains(PlatformPermissions.CodeRead) ? "read"
        : null;

    /// <summary>
    /// Desired Forgejo access for a user on one site repo. Site editors get push
    /// access to every Mode B repo: the permission "needed" to work on a site
    /// (<see cref="PlatformPermissions.SiteEdit"/> / <see cref="PlatformPermissions.SitePublish"/>,
    /// held by the Owner and admin roles) implies write on its source. SuperAdmins
    /// (who bypass tenant permission checks and thus hold no explicit grants) get
    /// write too. Explicit per-site <c>repo:{siteId}:read|write</c> grants still
    /// apply for finer-grained, non-editor access. Anything else → no collaborator.
    /// </summary>
    private static string? SiteAccess(Guid siteId, IReadOnlySet<string> perms, bool isSuperAdmin)
    {
        var canWrite = isSuperAdmin
            || perms.Contains(PlatformPermissions.SiteEdit)
            || perms.Contains(PlatformPermissions.SitePublish)
            || perms.Contains(PlatformPermissions.RepoWrite(siteId));
        return canWrite ? "write"
            : perms.Contains(PlatformPermissions.RepoRead(siteId)) || perms.Contains(PlatformPermissions.CodeRead) ? "read"
            : null;
    }

    private static (string Org, string Repo) SplitRepo(string fullName)
    {
        var i = fullName.IndexOf('/');
        return i < 0 ? (fullName, "") : (fullName[..i], fullName[(i + 1)..]);
    }
}
