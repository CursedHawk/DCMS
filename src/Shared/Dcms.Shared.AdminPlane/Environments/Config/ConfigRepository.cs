using Dcms.AdminApi.Git;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data.Tenancy;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// The workspace's configuration repository (ADR 0044): <c>{org}/configuration</c> in its Forgejo
/// org, one branch per environment that only the platform's machine account may push — people
/// change an environment through the console, its commits and its deployments, never by pushing
/// past their checks.
/// </summary>
public sealed class ConfigRepository(ForgejoClient forgejo, SiteGitService sites, IOptions<ForgejoOptions> options, TenancyDbContext db)
{
    public const string RepoName = "configuration";

    private readonly ForgejoOptions _opts = options.Value;

    public bool Enabled => _opts.Enabled;

    /// <summary>Who the platform's own commits are made by.</summary>
    public (string Name, string Email) Bot => (_opts.CommitterName, _opts.CommitterEmail);

    /// <summary>
    /// Makes the repository when the workspace has none (empty: the first commit is the
    /// conversion's), records it on the tenant, and locks every environment's branch to the bot.
    /// Idempotent.
    /// </summary>
    public async Task<string> EnsureAsync(Tenant tenant, IEnumerable<TenantEnvironment> environments, CancellationToken ct)
    {
        if (!Enabled) throw new InvalidOperationException("Git is not configured here (no Forgejo token).");
        var org = sites.OrgFor(tenant.Identifier);
        await forgejo.EnsureOrgAsync(org, ct);
        var repo = await forgejo.GetRepoAsync(org, RepoName, ct)
                   ?? await forgejo.CreateRepoAsync(org, RepoName, TenantEnvironment.Production, ct, autoInit: false);
        foreach (var environment in environments)
        {
            await forgejo.ProtectBranchAsync(org, RepoName, environment.BranchName, on: true, ct);
        }
        if (tenant.ConfigRepoFullName != repo.FullName || tenant.ConfigRepoId != repo.Id)
        {
            var row = await db.Tenants.FindAsync([tenant.Id], ct) ?? throw new InvalidOperationException("No such tenant.");
            row.ConfigRepoFullName = tenant.ConfigRepoFullName = repo.FullName;
            row.ConfigRepoId = tenant.ConfigRepoId = repo.Id;
            await db.SaveChangesAsync(ct);
        }
        return repo.FullName;
    }

    /// <summary>Lets only the bot push <paramref name="branch"/> of the configuration repository.</summary>
    public Task ProtectAsync(string fullName, string branch, CancellationToken ct)
    {
        var (org, repo) = (fullName[..fullName.IndexOf('/')], fullName[(fullName.IndexOf('/') + 1)..]);
        return forgejo.ProtectBranchAsync(org, repo, branch, on: true, ct);
    }

    /// <summary>A bare clone of <paramref name="fullName"/> for one job; dispose it to remove it.</summary>
    public ConfigRepoGit Open(string fullName) => new(new GitCli(_opts.Token), UrlFor(fullName));

    /// <summary>Where the platform reaches <paramref name="fullName"/> (any repository of the git server; the token travels in a header).</summary>
    public string UrlFor(string fullName)
    {
        var uri = new Uri(_opts.BaseUrl);
        return $"{uri.Scheme}://{uri.Authority}/{fullName}.git";
    }
}
