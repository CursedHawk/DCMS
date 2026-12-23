using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// <c>dcms.repos@1</c> (ADR 0029): one repository per plugin instance and environment, in the
/// tenant's Forgejo org beside its sites', bound by a <see cref="RepoBinding"/> the host's IDE
/// routes and git webhook read. A plugin reaches only its own instances' repositories, and binds
/// them only to its own permissions.
/// </summary>
public sealed class AdminPluginRepos(
    IPluginContext caller,
    SitesDbContext sites,
    CmsDbContext cms,
    TenantStore tenants,
    SiteGitService git,
    IServiceProvider services,
    Dcms.Shared.Kernel.Abstractions.ITenantContext tenant) : IPluginRepos
{
    private const int MaxCommitFiles = 200;
    private const int MaxCommitChars = 2 * 1024 * 1024;

    public async Task<RepoInfo> EnsureAsync(RepoSetup input, CancellationToken ct)
    {
        if (!git.Enabled)
        {
            throw new InvalidOperationException("The git backend is not configured.");
        }
        var (instanceId, environmentId) = await InstanceAsync(input.InstanceId, ct);
        var slug = await SlugAsync(instanceId, environmentId, ct);
        var (read, edit, publish) = (Own(input.ReadPermission, slug), Own(input.EditPermission, slug), Own(input.PublishPermission, slug));

        using var rls = RlsScope.Environment(caller.TenantId, environmentId);
        var binding = await Mine(instanceId).FirstOrDefaultAsync(ct);
        if (binding is null)
        {
            var tenant = await tenants.GetAsync(caller.TenantId.ToString())
                ?? throw new InvalidOperationException("Unknown tenant.");
            // ADR 0044: once the workspace's repositories are one per app, a new environment's
            // instance builds from its own code branch of the repository the others use.
            var shared = await SharedRepoAsync(slug, environmentId, ct);
            var repoName = shared ?? (await git.EnsureNamedRepoAsync(tenant.Identifier!, await NameAsync(instanceId, environmentId, ct), "app",
                SiteGitService.AppRepoOwner(instanceId), input.Seed ?? new Dictionary<string, string>(), authorName: null, authorEmail: null, ct)).RepoFullName;
            var (codeBranch, defaultBranch) = await HomeAsync(environmentId, repoName, ct);
            binding = new RepoBinding
            {
                Id = Guid.NewGuid(),
                TenantId = caller.TenantId,
                EnvironmentId = environmentId,
                PluginId = caller.PluginId,
                InstanceId = instanceId,
                RepoFullName = repoName,
                DefaultBranch = defaultBranch,
                ReleaseBranch = codeBranch,
            };
            sites.RepoBindings.Add(binding);
        }
        else if (await git.HeadShaAsync(binding.RepoFullName, binding.DefaultBranch, ct) is null)
        {
            // Its repository was deleted at the git server: made again under the name every environment's
            // binding has, as a site's is. Without the starter, which release would build in place of
            // the app's own code.
            if (await git.IsGoneAsync(binding.RepoFullName, ct))
            {
                var tenant = await tenants.GetAsync(caller.TenantId.ToString())
                    ?? throw new InvalidOperationException("Unknown tenant.");
                await git.EnsureRepoAsync(tenant.Identifier!, binding.RepoFullName[(binding.RepoFullName.IndexOf('/') + 1)..],
                    new Dictionary<string, string>(), authorName: null, authorEmail: null, ct);
            }
            await HomeAsync(environmentId, binding.RepoFullName, ct);
        }
        // The plugin owns what its permissions mean, and may change its mind across versions.
        (binding.ReadPermission, binding.EditPermission, binding.PublishPermission) = (read, edit, publish);
        await sites.SaveChangesAsync(ct);
        return await InfoAsync(binding, ct);
    }

    /// <summary>The environment's own live and working branches in the repository (ADR 0045), the live one locked.</summary>
    private async Task<(string Live, string Default)> HomeAsync(Guid environmentId, string repo, CancellationToken ct)
    {
        var home = await SharedRepoBranches.HomeAsync(services.GetRequiredService<TenancyDbContext>(), git, environmentId, repo, ct);
        await git.EnsureReleaseBranchAsync(repo, ct, home.Live);
        // Its editors get write on it in their own git (RepoAccessReconciler); release, which
        // builds, takes pushes from the platform only, for who may publish. Best-effort here:
        // the reconciler locks it again before it grants anyone write.
        try
        {
            await git.LockReleaseAsync(repo, locked: true, ct, home.Live);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
        {
            services.GetRequiredService<ILogger<AdminPluginRepos>>().LogWarning(e, "Could not protect release on {Repo}.", repo);
        }
        return home;
    }

    public async Task<RepoInfo?> GetAsync(RepoQuery input, CancellationToken ct)
    {
        var (instanceId, environmentId) = await InstanceAsync(input.InstanceId, ct);
        using var rls = RlsScope.Environment(caller.TenantId, environmentId);
        return await Mine(instanceId).AsNoTracking().FirstOrDefaultAsync(ct) is { } binding ? await InfoAsync(binding, ct) : null;
    }

    public async Task<RepoFiles> ReadFilesAsync(RepoFilesQuery input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        if (string.IsNullOrWhiteSpace(input.Reference))
        {
            throw new ContractValidationException("Name a branch or commit to read.");
        }
        return new RepoFiles(await git.ReadFilesAsync(binding.RepoFullName, Real(binding, input.Reference.Trim()), ct));
    }

    public async Task<RepoHead> HeadAsync(RepoHeadQuery input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        return new RepoHead(await git.HeadShaAsync(binding.RepoFullName, Real(binding, input.Branch), ct));
    }

    public async Task<RepoCommitResult> CommitAsync(RepoCommit input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        var branch = input.Branch?.Trim() ?? "";
        if (branch.Length is 0 or > 100 || IsEnvironmentBranch(binding, branch) || branch.Contains("..") || branch.StartsWith('-'))
        {
            throw new ContractValidationException("Commit to a working branch: release moves only by a merge.");
        }
        var ownership = await OwnershipAsync(binding, ct);
        if (!ownership.Owns(branch))
        {
            throw new ContractValidationException($"{branch} is another environment's code: it changes there, and reaches this one only by a deployment.");
        }
        var puts = input.Put ?? new Dictionary<string, string>();
        var deletes = input.Delete ?? [];
        if (puts.Count + deletes.Count is 0 or > MaxCommitFiles || puts.Values.Sum(v => (long)v.Length) > MaxCommitChars)
        {
            throw new ContractValidationException($"A commit changes 1 to {MaxCommitFiles} files, at most {MaxCommitChars / (1024 * 1024)} MB.");
        }
        // The same paths the IDE accepts: relative, no "..", no control characters.
        if (puts.Keys.Concat(deletes).FirstOrDefault(path => !SiteFileMap.IsSafePath(path)) is { } unsafePath)
        {
            throw new ContractValidationException($"'{unsafePath}' is not a path inside the repository.");
        }
        var branches = await git.BranchesAsync(binding.RepoFullName, ct);
        if (branches.All(b => b.Name != branch))
        {
            var from = input.From?.Trim() is { Length: > 0 } f ? f : binding.DefaultBranch;
            if (!ownership.Owns(Real(binding, from)))
            {
                throw new ContractValidationException($"{from} is another environment's code: it reaches this one only by a deployment.");
            }
            if (branches.All(b => b.Name != from))
            {
                throw new ContractValidationException($"There is no branch '{from}' to start '{branch}' from.");
            }
            await git.CreateBranchAsync(binding.RepoFullName, branch, from, ct);
        }
        var message = string.IsNullOrWhiteSpace(input.Message) ? "Update" : input.Message.Trim()[..Math.Min(input.Message.Trim().Length, 500)];
        var sha = await git.CommitDeltaAsync(binding.RepoFullName, branch, message, puts, deletes, authorName: null, authorEmail: null, ct);
        return new RepoCommitResult(sha);
    }

    public async Task<RepoMergeResult> MergeAsync(RepoMerge input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        var @base = string.IsNullOrWhiteSpace(input.Base) ? SiteGitService.ReleaseBranch : input.Base.Trim();
        if (@base != SiteGitService.ReleaseBranch && IsEnvironmentBranch(binding, @base))
        {
            throw new ContractValidationException("Another environment's code moves only by a deployment.");
        }
        if (string.IsNullOrWhiteSpace(input.Head))
        {
            throw new ContractValidationException("Name the branch to merge.");
        }
        var ownership = await OwnershipAsync(binding, ct);
        if (!ownership.Owns(Real(binding, @base)) || !ownership.Owns(Real(binding, input.Head.Trim())))
        {
            throw new ContractValidationException("Another environment's code moves only by a deployment.");
        }
        if (@base == SiteGitService.ReleaseBranch)
        {
            // As the IDE's routes refuse it: where deployments manage the instance's code.
            if (await ManagedAsync(binding, ct))
            {
                throw new ContractConflictException("This environment takes this app's code from deployments: change it where they come from.");
            }
            try { await git.EnsureWebhookAsync(binding.RepoFullName, ct); } catch { /* best effort, as the IDE */ }
        }
        var outcome = await git.MergeAsync(binding.RepoFullName, Real(binding, @base), input.Head.Trim(), ct);
        return new RepoMergeResult(outcome.Merged, outcome.UpToDate, outcome.Sha, outcome.Conflicts.Select(c => c.Path).ToList());
    }

    public async Task<RepoAdoptResult> AdoptAsync(RepoAdopt input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        var branch = input.Branch?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(input.Sha) || branch.Length is 0 or > 100 || branch.Contains("..") || branch.StartsWith('-'))
        {
            throw new ContractValidationException("Name a commit and the branch to put it on.");
        }
        branch = Real(binding, branch);
        var sources = await SourcesAsync(binding, input.Sha.Trim(), ct);
        if ((await git.BranchesAsync(binding.RepoFullName, ct)).All(b => b.Name != branch))
        {
            await git.CreateBranchAsync(binding.RepoFullName, branch, binding.DefaultBranch, ct);
        }
        var message = string.IsNullOrWhiteSpace(input.Message) ? "Deploy" : input.Message.Trim()[..Math.Min(input.Message.Trim().Length, 500)];
        return new RepoAdoptResult(await git.PutTreeAsync(sources, binding.RepoFullName, input.Sha.Trim(), branch, message, ct));
    }

    public async Task<RepoContent> ContentAsync(RepoContentQuery input, CancellationToken ct)
    {
        var binding = await BindingAsync(input.InstanceId, ct);
        if (string.IsNullOrWhiteSpace(input.Sha)) throw new ContractValidationException("Name a commit.");
        var sha = input.Sha.Trim();
        return new RepoContent(await Dcms.AdminApi.Environments.Config.CodeContent.TreeAsync(
            services.GetRequiredService<Dcms.AdminApi.Environments.Config.ConfigRepository>(), [binding.RepoFullName, .. await SourcesAsync(binding, sha, ct)], sha, ct));
    }

    /// <summary>
    /// Where a commit of the instance's code may be: this plugin's repositories for the same instance
    /// slug in the tenant's other environments, and an imported package's code branches.
    /// </summary>
    private async Task<List<string>> SourcesAsync(RepoBinding binding, string sha, CancellationToken ct)
    {
        var slug = await SlugAsync(binding, ct) ?? throw new ContractValidationException("Unknown instance for this plugin.");
        // rls: platform -- this plugin's repositories for the same instance slug in this tenant's
        // other environments: the code the tenant's own deployment moves; nothing else is read.
        using (RlsScope.Platform())
        {
            var instances = await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.TenantId == caller.TenantId && p.PluginId == caller.PluginId && p.Slug == slug && p.Id != binding.InstanceId)
                .Select(p => p.Id).ToListAsync(ct);
            var sources = await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking()
                .Where(b => b.TenantId == caller.TenantId && b.PluginId == caller.PluginId && instances.Contains(b.InstanceId))
                .Select(b => b.RepoFullName).ToListAsync(ct);
            // ADR 0045 S4: an imported package's code is on its solution repository's code/ branches.
            sources.AddRange(await Dcms.AdminApi.Environments.SolutionRepoQuery.CodeSourcesAsync(
                services.GetRequiredService<TenancyDbContext>(), git, caller.TenantId, caller.PluginId, slug, sha, ct));
            return sources;
        }
    }

    /// <summary>The repository another environment's instance of the same slug uses, when the workspace shares them.</summary>
    private async Task<string?> SharedRepoAsync(string? slug, Guid environmentId, CancellationToken ct)
    {
        var tenancy = services.GetRequiredService<TenancyDbContext>();
        // rls: platform -- this tenant's flag; then this plugin's repository for the same slug in the
        // tenant's other environments.
        using var _ = RlsScope.Platform();
        var unified = await tenancy.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Id == caller.TenantId.ToString()).Select(t => t.CodeReposUnifiedAt).FirstOrDefaultAsync(ct);
        if (unified is null || slug is null) return null;
        var instances = await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.TenantId == caller.TenantId && p.PluginId == caller.PluginId && p.Slug == slug && p.EnvironmentId != environmentId)
            .Select(p => p.Id).ToListAsync(ct);
        return await sites.RepoBindings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.TenantId == caller.TenantId && b.PluginId == caller.PluginId && instances.Contains(b.InstanceId))
            .Select(b => b.RepoFullName).FirstOrDefaultAsync(ct);
    }

    /// <summary>A plugin's "release" is this environment's release branch, whatever it is named in a shared repository (ADR 0044).</summary>
    private static string Real(RepoBinding binding, string branch) =>
        branch == SiteGitService.ReleaseBranch ? binding.ReleaseBranch : branch;

    /// <summary>This environment's branches of the binding's repository (ADR 0045).</summary>
    private Task<BranchOwnership> OwnershipAsync(RepoBinding binding, CancellationToken ct) =>
        SharedRepoBranches.OwnershipAsync(sites, services.GetRequiredService<TenancyDbContext>(),
            binding.TenantId, binding.EnvironmentId, binding.RepoFullName, binding.ReleaseBranch, siteId: null, ct);

    /// <summary>A branch some environment builds from: moved only by a merge or a deployment, never committed to.</summary>
    private static bool IsEnvironmentBranch(RepoBinding binding, string branch) =>
        branch == SiteGitService.ReleaseBranch || branch == binding.ReleaseBranch || branch.StartsWith("env/", StringComparison.Ordinal);

    private async Task<string?> SlugAsync(RepoBinding binding, CancellationToken ct) =>
        caller.Instance?.InstanceId == binding.InstanceId
            ? caller.Instance.Slug
            : await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                .Where(p => p.Id == binding.InstanceId && p.TenantId == caller.TenantId).Select(p => p.Slug).FirstOrDefaultAsync(ct);

    /// <summary>Whether this environment leaves the instance's code to deployments: the plugin's own kind, by slug.</summary>
    private async Task<bool> ManagedAsync(RepoBinding binding, CancellationToken ct) =>
        await SlugAsync(binding, ct) is { } slug
        && await Environments.EnvironmentManagedRefusal.RefuseIfManagedAsync(services, tenant, caller.PluginId, slug, ct) is not null;

    private async Task<RepoBinding> BindingAsync(Guid? requested, CancellationToken ct)
    {
        var (instanceId, environmentId) = await InstanceAsync(requested, ct);
        using var rls = RlsScope.Environment(caller.TenantId, environmentId);
        return await Mine(instanceId).AsNoTracking().FirstOrDefaultAsync(ct)
            ?? throw new ContractValidationException("This instance has no repository yet.");
    }

    private IQueryable<RepoBinding> Mine(Guid instanceId) =>
        sites.RepoBindings.IgnoreTenantFilter().Where(r =>
            r.TenantId == caller.TenantId && r.PluginId == caller.PluginId && r.InstanceId == instanceId);

    /// <summary>
    /// The instance being served, or — outside one — an explicitly named instance, which must
    /// belong to the calling plugin in the calling tenant. Its environment is where its
    /// repository lives.
    /// </summary>
    private async Task<(Guid Instance, Guid Environment)> InstanceAsync(Guid? requested, CancellationToken ct)
    {
        if (caller.Instance is { } own)
        {
            if (requested is { } other && other != own.InstanceId)
            {
                throw new ContractValidationException("A repository can only be addressed on the instance being served.");
            }
            return (own.InstanceId, own.EnvironmentId);
        }
        if (requested is not { } id)
        {
            throw new ContractValidationException("No instance in this context; pass InstanceId.");
        }
        // Any of the tenant's environments: which one is what this finds out. The tenant and plugin are named.
        using var rls = RlsScope.Platform();
        var owned = await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == id && p.TenantId == caller.TenantId && p.PluginId == caller.PluginId)
            .Select(p => (Guid?)p.EnvironmentId).FirstOrDefaultAsync(ct);
        return owned is { } environment ? (id, environment) : throw new ContractValidationException("Unknown instance for this plugin.");
    }

    /// <summary>
    /// A permission the caller may bind its repository to: one of its own, never another plugin's or
    /// the platform's — on the repository's instance, as plugin permissions are held per instance.
    /// </summary>
    private string Own(string permission, string slug)
    {
        var key = PluginPermissions.Resolve(caller.PluginId, permission ?? "");
        return PluginPermissions.TryParse(key, out var owner, out var keySlug, out _) && owner == caller.PluginId && keySlug is null
            ? PluginPermissions.ForInstance(key, slug)
            : throw new ContractValidationException($"'{permission}' is not one of plugin '{caller.PluginId}''s permissions.");
    }

    private async Task<string> SlugAsync(Guid instanceId, Guid environmentId, CancellationToken ct)
    {
        if (caller.Instance is { } own && own.InstanceId == instanceId)
        {
            return own.Slug;
        }
        using var rls = RlsScope.Environment(caller.TenantId, environmentId);
        return await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == instanceId && p.TenantId == caller.TenantId).Select(p => p.Slug).FirstAsync(ct);
    }

    /// <summary>The app's name, which its repository is named after.</summary>
    private async Task<string> NameAsync(Guid instanceId, Guid environmentId, CancellationToken ct)
    {
        using var rls = RlsScope.Environment(caller.TenantId, environmentId);
        var app = await cms.PluginInstances.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == instanceId && p.TenantId == caller.TenantId).Select(p => new { p.Name, p.Slug }).FirstAsync(ct);
        return string.IsNullOrWhiteSpace(app.Name) ? app.Slug : app.Name;
    }

    private async Task<RepoInfo> InfoAsync(RepoBinding binding, CancellationToken ct)
    {
        var (http, ssh) = git.CloneUrls(binding.RepoFullName);
        return new RepoInfo(binding.Id, binding.RepoFullName, binding.DefaultBranch, http, ssh, await ManagedAsync(binding, ct));
    }
}
