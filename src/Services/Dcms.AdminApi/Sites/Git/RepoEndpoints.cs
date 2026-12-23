using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Sites.Git;

/// <summary>
/// The web IDE's routes for a plugin's repository (ADR 0029): the same shapes as a site's
/// <c>/api/admin/sites/{id}/ide|git/…</c>, so the IDE only swaps its prefix, handled by the
/// same <see cref="GitWorkspaces"/>. What differs is who may: the repository's
/// <see cref="RepoBinding"/> names its owner's permissions — read to look, edit to change and
/// commit, publish to merge into <c>release</c>, which is what a push builds from.
/// </summary>
public static class RepoEndpoints
{
    private const string Resource = "repository";

    public static IEndpointRouteBuilder MapRepoEndpoints(this IEndpointRouteBuilder app)
    {
        var repo = app.MapGroup("/api/admin/repos/{id:guid}").RequireAuthorization()
            // Every route checks, in WithAsync, the permission the repository's binding names for
            // it: which one depends on the row, so the endpoint table cannot carry it.
            .PermissionExempt("Gated by the permission the repository's binding names (RepoEndpoints.WithAsync).");

        repo.MapGet("/git", (Guid id, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, IAuthorizationService authz,
                CurrentUser user, RepoAccessReconciler repoAccess, CancellationToken ct) =>
            WithAsync(id, Need.Read, http, services, tenant, db, authz, ct, async (binding, _) =>
            {
                // Self-heal, as a site's git panel does: the caller's own git access follows the
                // binding's permissions (write for editors, read for readers; release is the platform's).
                if (user.UserId is Guid uid && !string.IsNullOrWhiteSpace(user.Email))
                {
                    await repoAccess.ReconcileUserBindingAsync(binding.TenantId, uid, user.Email!, binding, ct, user.IsSuperAdmin);
                }
                var write = (await authz.AuthorizeAsync(http.User, null, new PermissionRequirement(binding.EditPermission))).Succeeded;
                var (httpUrl, ssh) = git.CloneUrls(binding.RepoFullName);
                return Results.Ok(new
                {
                    enabled = git.Enabled,
                    provisioned = true,
                    repo = binding.RepoFullName,
                    branch = binding.DefaultBranch,
                    httpUrl,
                    sshUrl = ssh,
                    provisionedAt = binding.CreatedAt,
                    // What the caller's own git may do: clone and pull, and push unless "read".
                    access = write ? "write" : "read",
                });
            }))
            .Cli("repos.git", "An app's repository: clone URLs and what your own git may do there.", CliRisk.Read);

        repo.MapGet("/ide", (Guid id, string? branch, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, CurrentUser user,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct,
                (_, ws) => GitWorkspaces.LoadDraftAsync(ws, branch, fallbackSeed: null, db, git, user, ct)))
                .Cli("repos.files", "Your working draft of an app repository's branch: every file and its hash (opening it creates the draft).", CliRisk.Read);

        repo.MapPatch("/ide/files", (Guid id, string? branch, SaveFilesRequest body, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, CurrentUser user,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct,
                (_, ws) => GitWorkspaces.SaveFilesAsync(ws, branch, body, db, user, ct)))
            .WithAudit(AuditActions.RepoFilesChanged, Resource)
            .Cli("repos.write-files", "Writes files into your draft: put {path: {content, baseHash}} and delete [{path, baseHash}]; 409 names files changed meanwhile.", CliRisk.Safe);

        repo.MapGet("/git/branches", (Guid id, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Read, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.BranchesAsync(ws, git, ct)))
            .Cli("repos.branches", "An app repository's branches.", CliRisk.Read);

        repo.MapGet("/git/history", (Guid id, string? branch, int? limit, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Read, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.HistoryAsync(ws, branch, limit, git, ct)))
            .Cli("repos.history", "A branch's commits, newest first.", CliRisk.Read);

        repo.MapGet("/git/changes", (Guid id, string? branch, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, CurrentUser user,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.ChangesAsync(ws, branch, db, user, git, ct)))
            .Cli("repos.changes", "What your draft changes against the branch's head.", CliRisk.Read);

        repo.MapGet("/git/compare", (Guid id, string head, string? @base, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Read, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.CompareAsync(ws, head, @base, git, ct)))
            .Cli("repos.compare", "What merging one branch into another would bring.", CliRisk.Read);

        repo.MapPost("/git/commit", (Guid id, CommitRequest body, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, CurrentUser user,
                IAuthorizationService authz, CancellationToken ct) =>
            // A commit straight onto release ships it, as a merge into release does: the workspace's
            // RefuseRelease asks for the publish permission on the branch the handler itself resolves.
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct,
                (_, ws) => GitWorkspaces.CommitAsync(ws, body, db, user, git, ct)))
            .WithAudit(AuditActions.RepoCommitted, Resource)
            .Cli("repos.commit", "Commits your draft to its branch. If the branch moved, 409 lists files changed on both sides; send resolutions {path: content} for exactly those.", CliRisk.Safe);

        repo.MapPost("/git/branches", (Guid id, CreateBranchRequest body, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.CreateBranchAsync(ws, body, git, ct)))
            .WithAudit(AuditActions.RepoBranchCreated, Resource)
            .Cli("repos.create-branch", "Creates a branch from another.", CliRisk.Safe);

        repo.MapPost("/git/merge", (Guid id, MergeRequest body, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git, CurrentUser user,
                IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, IsRelease(body.Base, emptyIsRelease: true) ? Need.Publish : Need.Edit, http, services, tenant, db, authz, ct,
                (_, ws) => GitWorkspaces.MergeAsync(ws, body, user, git, ct)))
            .WithAudit(AuditActions.RepoMerged, Resource)
            .Cli("repos.merge", "Merges a branch into another (release by default, which builds a deployment).", CliRisk.Dangerous);

        repo.MapPost("/git/merge/resolve", (Guid id, ResolveMergeRequest body, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git,
                CurrentUser user, IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, IsRelease(body.Base, emptyIsRelease: true) ? Need.Publish : Need.Edit, http, services, tenant, db, authz, ct,
                (_, ws) => GitWorkspaces.ResolveMergeAsync(ws, body, user, git, ct)))
            .WithAudit(AuditActions.RepoMergeResolved, Resource)
            .Cli("repos.merge-resolve", "Completes a conflicted merge with each file's resolved content.", CliRisk.Dangerous);

        repo.MapPost("/git/restore", (Guid id, GitRestoreRequest body, string? branch, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, SiteGitService git,
                CurrentUser user, IAuthorizationService authz, CancellationToken ct) =>
            WithAsync(id, Need.Edit, http, services, tenant, db, authz, ct, (_, ws) => GitWorkspaces.RestoreAsync(ws, body, branch, db, user, git, ct)))
            .WithAudit(AuditActions.RepoRestored, Resource)
            .Cli("repos.restore", "Loads an earlier commit's files into your draft (nothing is committed).", CliRisk.Safe);

        return app;
    }

    private enum Need
    {
        Read,
        Edit,
        Publish,
    }

    /// <summary>A branch some environment builds from (<c>release</c>, or <c>env/…</c> in a shared repository): moving it needs publish.</summary>
    private static bool IsRelease(string? branch, bool emptyIsRelease = false) =>
        string.IsNullOrWhiteSpace(branch) ? emptyIsRelease
        : branch.Trim() == SiteGitService.ReleaseBranch || branch.Trim().StartsWith("env/", StringComparison.Ordinal);

    /// <summary>The binding in the request's tenant and environment, if the caller holds the permission it names for <paramref name="need"/>.</summary>
    private static async Task<IResult> WithAsync(
        Guid id, Need need, HttpContext http, IServiceProvider services, ITenantContext tenant, SitesDbContext db, IAuthorizationService authz, CancellationToken ct,
        Func<RepoBinding, GitWorkspace, Task<IResult>> handle)
    {
        var binding = await db.RepoBindings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
        if (binding is null)
        {
            return Results.NotFound();
        }
        var permission = need switch
        {
            Need.Read => binding.ReadPermission,
            Need.Edit => binding.EditPermission,
            _ => binding.PublishPermission,
        };
        if (!(await authz.AuthorizeAsync(http.User, null, new PermissionRequirement(permission))).Succeeded)
        {
            return Results.Forbid();
        }
        // The repository's live channel (ADR 0031): open IDEs learn of commits, merges and draft writes as they happen.
        var live = services.GetRequiredService<SiteLiveUpdates>();
        Task<BranchOwnership>? ownership = null; // once per request
        var workspace = new GitWorkspace(binding.Id, binding.TenantId, binding.RepoFullName, binding.DefaultBranch,
            Announce: (branch, sha, message, author, actor, token) => AnnounceAsync(live, binding, branch, sha, message, author, actor, token),
            AnnounceDraft: (update, token) => live.DraftChangedAsync(binding.TenantId, update, token),
            RefuseRelease: async token =>
            {
                // Release is what builds: an environment that leaves this instance's code to
                // deployments (the plugin's own kind, by slug) takes it from them only, as a site's release.
                var slug = await services.GetRequiredService<CmsDbContext>().PluginInstances.AsNoTracking()
                    .Where(p => p.Id == binding.InstanceId).Select(p => p.Slug).FirstOrDefaultAsync(token);
                if (slug is not null
                    && await EnvironmentManagedRefusal.RefuseIfManagedAsync(services, tenant, binding.PluginId, slug, token) is { } managed)
                {
                    return managed;
                }
                return (await authz.AuthorizeAsync(http.User, null, new PermissionRequirement(binding.PublishPermission))).Succeeded
                    ? null
                    : Results.Forbid();
            },
            LiveBranch: binding.ReleaseBranch,
            Ownership: token => ownership ??= SharedRepoBranches.OwnershipAsync(
                services.GetRequiredService<SitesDbContext>(), services.GetRequiredService<TenancyDbContext>(),
                binding.TenantId, binding.EnvironmentId, binding.RepoFullName, binding.ReleaseBranch, siteId: null, token),
            CanEdit: async () => (await authz.AuthorizeAsync(http.User, null, new PermissionRequirement(binding.EditPermission))).Succeeded);
        return await handle(binding, workspace);
    }

    /// <summary>
    /// Tells everyone with the repository open that <paramref name="branch"/> moved: from the IDE,
    /// or from a push made outside it (a desktop clone, ADR 0031), which the webhook reports.
    /// A no-op without a sha, as a site's: a merge that changed nothing has none.
    /// </summary>
    public static Task AnnounceAsync(SiteLiveUpdates live, RepoBinding binding, string branch, string? sha, string? message,
        string? author, Guid? actor, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(sha)
            ? Task.CompletedTask
            : live.CommitPushedAsync(binding.TenantId, new CommitUpdate(binding.Id, branch, sha, SiteLiveUpdates.Short(sha)!, message, author, actor,
                DateTimeOffset.UtcNow), ct);
}
