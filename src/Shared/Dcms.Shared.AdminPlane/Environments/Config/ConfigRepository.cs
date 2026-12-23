using Dcms.AdminApi.Git;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// The workspace's configuration repository (ADR 0044): <c>{org}/configuration</c> in its Forgejo
/// org, one branch per environment that only the platform's machine account may push — people
/// change an environment through the console, its commits and its deployments, never by pushing
/// past their checks.
/// </summary>
public sealed class ConfigRepository(
    ForgejoClient forgejo, SiteGitService sites, IOptions<ForgejoOptions> options, TenancyDbContext db, IServiceProvider services,
    ILogger<ConfigRepository> logger)
{

    private readonly ForgejoOptions _opts = options.Value;

    public bool Enabled => _opts.Enabled;

    /// <summary>Who the platform's own commits are made by.</summary>
    public (string Name, string Email) Bot => (_opts.CommitterName, _opts.CommitterEmail);

    /// <summary>
    /// Makes the workspace's main-lane repository when it has none (empty: the first commit is the
    /// conversion's) -- <c>default</c> for a new workspace (ADR 0048) -- records it on the tenant and
    /// its main lane, and locks every environment's branch to the bot. Idempotent.
    /// </summary>
    public async Task<string> EnsureAsync(Tenant tenant, IEnumerable<TenantEnvironment> environments, CancellationToken ct)
    {
        if (!Enabled) throw new InvalidOperationException("Git is not configured here (no Forgejo token).");
        var org = sites.OrgFor(tenant.Identifier);
        await forgejo.EnsureOrgAsync(org, ct);
        var tenantId = Guid.Parse(tenant.Id);
        using var rls = RlsScope.Tenant(tenantId);
        var lanes = await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking().Where(l => l.TenantId == tenantId).ToListAsync(ct);
        var all = environments.ToList();
        // Always "default" at first: a name no code repository takes, so an existing repository found
        // by it is this one from an earlier try. A workspace with stages has it renamed after its main
        // lane by LaneRepoConversion, which checks the name is free.
        var name = tenant.ConfigRepoFullName is { } held ? LaneRepos.ShortName(held) : LaneRepos.Default;
        var repo = await forgejo.GetRepoAsync(org, name, ct)
                   ?? (tenant.ConfigRepoFullName is null ? null : await forgejo.RenamedToAsync(org, name, ct))
                   ?? await forgejo.CreateRepoAsync(org, name, TenantEnvironment.Production, ct, autoInit: false);
        await ProtectAndHookAsync(org, repo, all, ct);
        await RecordAsync(tenant, lanes.FirstOrDefault(l => l.Id == tenantId), repo, ct);
        // A new workspace starts with its lanes' repositories in place: nothing to convert.
        if (tenant.LaneReposAt is null && lanes.Count <= 1 && all.Count <= 1 && await db.Tenants.FindAsync([tenant.Id], ct) is { } fresh)
        {
            fresh.LaneReposAt = tenant.LaneReposAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return repo.FullName;
    }

    /// <summary>
    /// The repository of <paramref name="lane"/> (ADR 0048), made as <paramref name="name"/> when it
    /// has none, with <paramref name="environments"/>' branches locked to the bot. Refused when the
    /// workspace already has another repository of that name.
    /// </summary>
    public async Task<ForgejoClient.RepoInfo> EnsureLaneAsync(
        Tenant tenant, EnvironmentLane lane, string name, IEnumerable<TenantEnvironment> environments, CancellationToken ct)
    {
        if (!Enabled) throw new InvalidOperationException("Git is not configured here (no Forgejo token).");
        var org = sites.OrgFor(tenant.Identifier);
        await forgejo.EnsureOrgAsync(org, ct);
        var repo = lane.RepoFullName is { } held
            ? await forgejo.GetRepoAsync(org, LaneRepos.ShortName(held), ct) ?? await forgejo.RenamedToAsync(org, LaneRepos.ShortName(held), ct)
            : null;
        var made = repo is null;
        if (repo is null)
        {
            if (await forgejo.GetRepoAsync(org, name, ct) is not null)
            {
                throw new EnvironmentMigrationException("environments.errors.laneRepoTaken", name);
            }
            repo = await forgejo.CreateRepoAsync(org, name, TenantEnvironment.Production, ct, autoInit: false);
        }
        await ProtectAndHookAsync(org, repo, environments, ct);
        await RecordAsync(tenant, lane, repo, ct);
        // A new lane repository opens to the workspace's people now, not at the next hourly sweep.
        // Resolved late: the reconciler is not needed on every path that uses this class.
        if (made) await services.GetRequiredService<RepoAccessReconciler>().ReconcileMembersAsync(Guid.Parse(tenant.Id), ct);
        return repo;
    }

    /// <summary>Renames <paramref name="lane"/>'s repository to follow the lane (ADR 0048); Forgejo redirects the old address.</summary>
    public async Task RenameLaneAsync(Tenant tenant, EnvironmentLane lane, string name, CancellationToken ct)
    {
        if (!Enabled || lane.RepoFullName is not { } held || LaneRepos.ShortName(held) == name) return;
        var org = sites.OrgFor(tenant.Identifier);
        if (await forgejo.GetRepoAsync(org, name, ct) is not null)
        {
            throw new EnvironmentMigrationException("environments.errors.laneRepoTaken", name);
        }
        await forgejo.RenameRepoAsync(org, LaneRepos.ShortName(held), name, ct);
        var repo = await forgejo.GetRepoAsync(org, name, ct) ?? throw new InvalidOperationException($"{org}/{name} is not there after its rename.");
        await RecordAsync(tenant, lane, repo, ct);
    }

    /// <summary>Deletes the repository of a lane that has gone (its environments with it).</summary>
    public async Task DeleteRepoAsync(string fullName, CancellationToken ct)
    {
        if (!Enabled) return;
        var org = fullName[..fullName.IndexOf('/')];
        if (await forgejo.GetRepoAsync(org, LaneRepos.ShortName(fullName), ct) is not null)
        {
            await forgejo.DeleteRepoAsync(org, LaneRepos.ShortName(fullName), ct);
        }
    }

    private async Task ProtectAndHookAsync(string org, ForgejoClient.RepoInfo repo, IEnumerable<TenantEnvironment> environments, CancellationToken ct)
    {
        foreach (var environment in environments)
        {
            await forgejo.ProtectBranchAsync(org, repo.Name, environment.BranchName, on: true, ct);
        }
        // GC4.1: every push is checked (config.validate-push), and a deleted branch takes its
        // preview with it; best effort, as for sites.
        try { await sites.EnsureWebhookAsync(repo.FullName, ct, deletes: true); } catch (HttpRequestException) { }
    }

    /// <summary>The lane's repository on its row; the main lane's on the tenant too.</summary>
    private async Task RecordAsync(Tenant tenant, EnvironmentLane? lane, ForgejoClient.RepoInfo repo, CancellationToken ct)
    {
        var tenantId = Guid.Parse(tenant.Id);
        using var rls = RlsScope.Tenant(tenantId);
        if (lane is not null && (lane.RepoFullName != repo.FullName || lane.RepoId != repo.Id))
        {
            var row = await db.EnvironmentLanes.IgnoreTenantFilter().FirstOrDefaultAsync(l => l.TenantId == tenantId && l.Id == lane.Id, ct);
            if (row is not null)
            {
                row.RepoFullName = lane.RepoFullName = repo.FullName;
                row.RepoId = lane.RepoId = repo.Id;
            }
        }
        if ((lane is null || lane.Id == tenantId) && (tenant.ConfigRepoFullName != repo.FullName || tenant.ConfigRepoId != repo.Id))
        {
            var row = await db.Tenants.FindAsync([tenant.Id], ct) ?? throw new InvalidOperationException("No such tenant.");
            row.ConfigRepoFullName = tenant.ConfigRepoFullName = repo.FullName;
            row.ConfigRepoId = tenant.ConfigRepoId = repo.Id;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A new, empty repository for a solution (ADR 0045), <c>{org}/{name}</c>, its pushes checked as
    /// the configuration repository's; null when the org already has a repository of that name.
    /// </summary>
    public async Task<ForgejoClient.RepoInfo?> CreateSolutionRepoAsync(Tenant tenant, string name, CancellationToken ct)
    {
        if (!Enabled) throw new InvalidOperationException("Git is not configured here (no Forgejo token).");
        var org = sites.OrgFor(tenant.Identifier);
        await forgejo.EnsureOrgAsync(org, ct);
        if (await forgejo.GetRepoAsync(org, name, ct) is not null) return null;
        var repo = await forgejo.CreateRepoAsync(org, name, TenantEnvironment.Production, ct, autoInit: false);
        try { await sites.EnsureWebhookAsync(repo.FullName, ct, deletes: true); } catch (HttpRequestException) { }
        return repo;
    }

    /// <summary>
    /// The webhook of configuration and solution repositories made before it heard deletions,
    /// brought up to date; once per repository per process, best effort.
    /// </summary>
    public async Task EnsureHooksAsync(IEnumerable<string> repos, CancellationToken ct)
    {
        if (!Enabled) return;
        foreach (var repo in repos)
        {
            if (!Hooked.TryAdd(repo, 0)) continue;
            try { await sites.EnsureWebhookAsync(repo, ct, deletes: true); }
            catch (HttpRequestException) { Hooked.TryRemove(repo, out _); }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Hooked = new(StringComparer.Ordinal);

    /// <summary>Lets only the bot push <paramref name="branch"/> of the configuration repository.</summary>
    /// <summary>Deletes <paramref name="branch"/>, its protection first (Forgejo keeps a protected branch from everyone).</summary>
    public async Task DeleteBranchAsync(string fullName, string branch, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        await forgejo.ProtectBranchAsync(org, repo, branch, on: false, ct);
        await forgejo.DeleteBranchAsync(org, repo, branch, ct);
    }

    public Task ProtectAsync(string fullName, string branch, CancellationToken ct, bool on = true)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        return forgejo.ProtectBranchAsync(org, repo, branch, on, ct);
    }

    /// <summary>Whether <paramref name="branch"/> has a lock of its own, as every environment's has.</summary>
    public Task<bool> IsProtectedAsync(string fullName, string branch, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        return forgejo.IsBranchProtectedAsync(org, repo, branch, ct);
    }

    /// <summary>
    /// Lifts <paramref name="branch"/>'s protection while <paramref name="move"/> runs, then puts it
    /// back. Forgejo refuses a force push to a protected branch to everyone, the bot included, so
    /// moving an environment's branch to another history (a conversion run again) takes this.
    /// shortcut: for that moment anyone with write may push the branch too; the push that follows
    /// is with lease, and a push landing between it and the protection is the reconciler's to report.
    /// </summary>
    public async Task<T> UnprotectedAsync<T>(string fullName, string branch, Func<Task<T>> move, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        await forgejo.ProtectBranchAsync(org, repo, branch, on: false, ct);
        try
        {
            return await move();
        }
        finally
        {
            await forgejo.ProtectBranchAsync(org, repo, branch, on: true, CancellationToken.None);
        }
    }

    /// <summary>The commit status a push's check posts (GC4.1).</summary>
    public const string CheckContext = "dcms/validate";

    /// <summary>Posts the check's outcome on a commit: success, or failure naming the first problems.</summary>
    public Task SetCheckAsync(string fullName, string sha, string state, string description, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        return forgejo.SetCommitStatusAsync(org, repo, sha, state, CheckContext, description, ct);
    }

    /// <summary>
    /// The check's state on a commit (success, failure, pending…), or null when it was never checked
    /// or Forgejo could not say: only shown, never relied on (a deployment checks each commit itself).
    /// </summary>
    public async Task<string?> CheckAsync(string fullName, string sha, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        try
        {
            return await forgejo.GetCommitStatusAsync(org, repo, sha, CheckContext, ct);
        }
        catch (HttpRequestException)
        {
            // Forgejo's status API answers 500 now and then: one commit's unknown check is no reason to fail the list.
            return null;
        }
    }

    /// <summary>
    /// GC4.3: a deploy request is a pull request from <paramref name="source"/> into an environment's
    /// branch. Nobody merges it in Forgejo (environment branches take merges from the platform only):
    /// its reviews are the approvals, and the platform's deployment is the merge.
    /// </summary>
    public async Task<ForgejoClient.PullSummary?> OpenDeployRequestAsync(string fullName, string source, string target, string title, string body, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        await forgejo.CreatePullAsync(org, repo, target, source, title, body, ct);
        return (await DeployRequestsAsync(fullName, target, ct)).FirstOrDefault(p => p.Head?.Ref == source);
    }

    /// <summary>The open deploy requests into <paramref name="target"/>'s branch.</summary>
    public async Task<List<ForgejoClient.PullSummary>> DeployRequestsAsync(string fullName, string target, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        return [.. (await forgejo.ListOpenPullsAsync(org, repo, ct)).Where(p => p.Base?.Ref == target)];
    }

    /// <summary>
    /// Closes the requests a deployment has answered: all the source had is in the target. Left open,
    /// one keeps its approvals, and a deployment rolled back could go out again on them. The deployment
    /// is done by now, so failing to close is logged, not thrown.
    /// </summary>
    public async Task CloseDeployRequestsAsync(string fullName, string source, string target, CancellationToken ct)
    {
        try
        {
            var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
            foreach (var request in (await DeployRequestsAsync(fullName, target, ct)).Where(p => p.Head?.Ref == source))
            {
                await forgejo.ClosePullAsync(org, repo, request.Number, ct);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or ForgejoApiException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The deploy requests from {Source} into {Target} in {Repo} are deployed but could not be closed.", source, target, fullName);
        }
    }

    /// <summary>What a platform approval's review says first: the approver's DCMS user id follows.</summary>
    public const string ApprovalMarker = "dcms-approval:";

    /// <summary>
    /// GC4.3: approval is given in DCMS, by a member, and recorded on the open request at exactly
    /// <paramref name="head"/> as a review by the bot naming them -- never read from who reviews in
    /// Forgejo, where an account's email is its owner's to change. Returns the request's number, or
    /// null when no request from <paramref name="source"/> is open at that head.
    /// </summary>
    public async Task<long?> ApproveAsync(string fullName, string source, string target, string head, Guid approver, string approverName, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        var request = (await DeployRequestsAsync(fullName, target, ct)).FirstOrDefault(p => p.Head?.Ref == source && p.Head?.Sha == head);
        if (request is null) return null;
        await forgejo.SubmitBotReviewAsync(org, repo, request.Number, head, $"{ApprovalMarker}{approver}\n\nApproved in DCMS by {approverName}.", ct);
        return request.Number;
    }

    /// <summary>
    /// The DCMS users who approved the open request from <paramref name="source"/> into
    /// <paramref name="target"/> at exactly <paramref name="head"/>: the bot's approval reviews on
    /// that commit, nobody else's. Empty when no such request is open at that head.
    /// </summary>
    public async Task<List<Guid>> ApproversAsync(string fullName, string source, string target, string head, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        var request = (await DeployRequestsAsync(fullName, target, ct)).FirstOrDefault(p => p.Head?.Ref == source && p.Head?.Sha == head);
        if (request is null) return [];
        var bot = await forgejo.BotLoginAsync(ct);
        return [.. (await forgejo.ListReviewsAsync(org, repo, request.Number, ct))
            .Where(r => r.User?.Login == bot && r.CommitId == head && !r.Dismissed && r.Body is { } body && body.StartsWith(ApprovalMarker, StringComparison.Ordinal))
            .Select(r => Guid.TryParse(r.Body![ApprovalMarker.Length..].Split('\n', 2)[0].Trim(), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()];
    }

    /// <summary><paramref name="fullName"/>'s mirror, up to date with the git server; dispose it when done.</summary>
    public ConfigRepoGit Open(string fullName) => new(new GitCli(_opts.Token), UrlFor(fullName), _opts.MirrorDir);

    /// <summary>A bare clone of a git bundle file (<see cref="ConfigRepoGit.BundleAsync"/>), to read it.</summary>
    public ConfigRepoGit OpenBundle(string path) => new(new GitCli(_opts.Token), path);

    /// <summary>Where the platform reaches <paramref name="fullName"/> (any repository of the git server; the token travels in a header).</summary>
    public string UrlFor(string fullName)
    {
        var uri = new Uri(_opts.BaseUrl);
        return $"{uri.Scheme}://{uri.Authority}/{fullName}.git";
    }
}
