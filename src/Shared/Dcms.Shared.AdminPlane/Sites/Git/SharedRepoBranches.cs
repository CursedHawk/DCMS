using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// ADR 0044: once environments share a repository, the branches each of them builds or publishes
/// from belong to that environment alone. Nobody reaches them from another environment -- not
/// through the IDE, not by adopting one as a publishing branch -- and at the git server they take
/// pushes from the platform only (<see cref="ProtectAsync"/>), so write access to a shared
/// repository moves nothing live anywhere.
/// </summary>
public static class SharedRepoBranches
{
    /// <summary>Every branch an environment other than <paramref name="environmentId"/> builds or publishes from in <paramref name="repo"/>.</summary>
    public static async Task<HashSet<string>> OthersAsync(SitesDbContext db, string repo, Guid environmentId, CancellationToken ct)
    {
        // rls: platform -- the branch names of the rows that share this one repository, in the
        // tenant's other environments; nothing else is read.
        using var _ = RlsScope.Platform();
        var sites = await db.Sites.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.GitRepoFullName == repo && s.EnvironmentId != environmentId)
            .Select(s => new { s.Id, s.GitReleaseBranch }).ToListAsync(ct);
        var ids = sites.Select(s => s.Id).ToList();
        var publishing = await db.PublishBranches.IgnoreQueryFilters().AsNoTracking()
            .Where(p => ids.Contains(p.SiteId)).Select(p => p.Branch).ToListAsync(ct);
        var bindings = await db.RepoBindings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.RepoFullName == repo && b.EnvironmentId != environmentId).Select(b => b.ReleaseBranch).ToListAsync(ct);
        return [.. sites.Select(s => s.GitReleaseBranch), .. publishing, .. bindings];
    }

    /// <summary>The branch an environment builds from in a shared repository: production's <c>release</c>, any other's <c>env/{name}</c>.</summary>
    public static string LiveBranch(TenantEnvironment? environment) =>
        environment?.CodeBranch ?? (environment is null || environment.IsProduction ? SiteGitService.ReleaseBranch : $"env/{environment.Name}");

    /// <summary>The branch an environment's editors open first: production's <c>main</c>, any other's <c>{name}/main</c>.</summary>
    public static string DefaultBranch(TenantEnvironment? environment) =>
        environment is null || environment.IsProduction ? SiteGitService.DefaultBranch : $"{environment.Name}/{SiteGitService.DefaultBranch}";

    /// <summary>
    /// Which branches of <paramref name="repo"/> are this environment's code (ADR 0045): its live
    /// branch, its own publishing branches, and its namespace. Code never changes from another
    /// environment; it moves there only by a deployment.
    /// </summary>
    public static async Task<BranchOwnership> OwnershipAsync(
        SitesDbContext db, TenancyDbContext tenancy, Guid tenantId, Guid environmentId, string repo, string live, Guid? siteId, CancellationToken ct)
    {
        List<TenantEnvironment> environments;
        // rls: platform -- the names of this tenant's environments, which name the branch namespaces.
        using (RlsScope.Platform())
        {
            environments = await tenancy.Environments.IgnoreQueryFilters().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
        }
        var own = siteId is { } id
            ? (await db.PublishBranches.IgnoreTenantFilter().AsNoTracking().Where(p => p.SiteId == id).Select(p => p.Branch).ToListAsync(ct)).ToHashSet()
            : [];
        var here = environments.FirstOrDefault(e => e.Id == environmentId);
        return new BranchOwnership(live, here is null || here.IsProduction ? null : here.Name, own, await OthersAsync(db, repo, environmentId, ct),
            [.. environments.Where(e => e.Id != environmentId && !e.IsProduction).Select(e => e.Name)]);
    }

    /// <summary>
    /// A new repository row's branches in its environment: production builds <c>release</c> and works
    /// on <c>main</c>; any other environment builds <c>env/{name}</c> (laid from <c>main</c> unless it
    /// is there already) and works on <c>{name}/main</c>, laid from its own live branch -- never from
    /// another environment's code -- and its live branch takes pushes from the platform only.
    /// </summary>
    public static async Task<(string Live, string Default)> HomeAsync(
        TenancyDbContext tenancy, SiteGitService git, Guid environmentId, string repo, CancellationToken ct)
    {
        TenantEnvironment? environment;
        // rls: platform -- one environment's name and code branch.
        using (RlsScope.Platform())
        {
            environment = await tenancy.Environments.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(e => e.Id == environmentId, ct);
        }
        var (live, @default) = (LiveBranch(environment), DefaultBranch(environment));
        if (environment is { IsProduction: false })
        {
            await git.EnsureReleaseBranchAsync(repo, ct, live);
            if (await git.HeadShaAsync(repo, @default, ct) is null) await git.CreateBranchAsync(repo, @default, live, ct);
            await git.LockReleaseAsync(repo, locked: true, ct, live);
        }
        return (live, @default);
    }

    /// <summary>
    /// The Forgejo protection globs of an environment's namespace (ADR 0045): production's unprefixed
    /// names (<c>*</c> holds no <c>/</c>), any other's <c>{name}/**</c> and <c>import/{name}/**</c>. They
    /// never overlap each other, nor <c>env/*</c>; live and publishing branches are exact names, which
    /// Forgejo matches first. shortcut: production's nested names (feature/x) fall under no glob that
    /// would not overlap another environment's, so outside the console any writer of the repository
    /// may push them; the console refuses it. Upgrade when Forgejo gets rule priority.
    /// </summary>
    public static IReadOnlyList<string> Namespaces(TenantEnvironment environment) =>
        environment.IsProduction ? ["*"] : [$"{environment.Name}/**", $"import/{environment.Name}/**"];

    /// <summary>Whether <paramref name="repo"/> is shared by several environments.</summary>
    public static async Task<bool> IsSharedAsync(SitesDbContext db, string repo, CancellationToken ct)
    {
        // rls: platform -- how many environments' rows name this repository.
        using var _ = RlsScope.Platform();
        var envs = await db.Sites.IgnoreQueryFilters().AsNoTracking().Where(s => s.GitRepoFullName == repo).Select(s => s.EnvironmentId)
            .Concat(db.RepoBindings.IgnoreQueryFilters().AsNoTracking().Where(b => b.RepoFullName == repo).Select(b => b.EnvironmentId))
            .Distinct().CountAsync(ct);
        return envs > 1;
    }
}

/// <summary>
/// One environment's branches in a code repository (ADR 0045). Its own: its live branch, its
/// publishing branches, and its namespace: <c>{name}/…</c> (and <c>import/{name}/…</c>, which the
/// unification laid out) or, for production, every name no other environment's namespace holds.
/// Never its own: <c>release</c>, <c>env/*</c>, and every other environment's live or publishing branch.
/// </summary>
/// <param name="Name">The environment's name; null for production.</param>
/// <param name="Others">The names of the tenant's other non-production environments.</param>
public sealed record BranchOwnership(
    string Live, string? Name, IReadOnlySet<string> Own, IReadOnlySet<string> Foreign, IReadOnlyList<string> Others)
{
    public bool Owns(string branch)
    {
        if (branch == Live || Own.Contains(branch)) return true;
        if (Foreign.Contains(branch) || branch == SiteGitService.ReleaseBranch || branch.StartsWith("env/", StringComparison.Ordinal)) return false;
        return Name is null ? !Others.Any(o => InNamespace(o, branch)) : InNamespace(Name, branch);
    }

    /// <summary>The name a new branch gets here: as asked where that is this environment's, else in its namespace.</summary>
    public string NameFor(string wanted) => Name is null || Owns(wanted) ? wanted : $"{Name}/{wanted}";

    private static bool InNamespace(string environment, string branch) =>
        branch.StartsWith(environment + "/", StringComparison.Ordinal) || branch.StartsWith($"import/{environment}/", StringComparison.Ordinal);
}
