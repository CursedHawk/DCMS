using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dcms.AdminApi.Sites;

/// <summary>
/// What a site delete actually removed, so the caller can report partial success —
/// object storage and Forgejo are separate systems and can be down independently
/// of the database.
/// </summary>
public sealed record SiteDeletionResult(
    Guid SiteId,
    int BuildsDeleted,
    int DraftsDeleted,
    int DomainsUnlinked,
    int RolePermissionsRevoked,
    int ObjectsDeleted,
    bool RepoDeleted,
    bool StorageFailed);

/// <summary>
/// Deletes a site and everything that only exists because of it. Shared by the
/// site delete endpoint and (later) tenant deletion, so the cleanup steps live in
/// one place rather than being duplicated per caller.
///
/// Ordering is deliberate: the database rows go first — one transaction per schema, so
/// each is either fully cleaned or untouched — and the external systems (object storage,
/// Forgejo) are cleaned up afterwards on a best-effort basis. A failure there leaks bytes
/// or leaves an orphaned repo, both of which are recoverable by hand; the reverse order
/// risks a site row pointing at artifacts that are already gone, which the serving path
/// cannot recover from.
/// </summary>
public sealed class SiteDeleter(
    SitesDbContext sites,
    TenancyDbContext tenancy,
    IObjectStorage storage,
    IOptions<StorageOptions> storageOptions,
    SiteGitService git,
    IAuditRecorder audit,
    AuditScope scope,
    ILogger<SiteDeleter> logger)
{
    /// <summary>
    /// Whether any site or app binding of <paramref name="tenantId"/>, in any environment, still
    /// names <paramref name="repoFullName"/>. Since code is one repository shared by every
    /// environment (ADR 0044), a site or an environment that goes takes only its rows: the
    /// repository goes with the last of them. Deleting it with the first took every other
    /// environment's code (test1, 2026-12-11).
    /// </summary>
    public async Task<bool> RepoInUseAsync(Guid tenantId, string repoFullName, CancellationToken ct)
    {
        // rls: platform -- every environment of this one tenant, which the query names.
        using var rls = Dcms.Shared.Data.Rls.RlsScope.Platform();
        return await sites.Sites.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenantId && s.GitRepoFullName == repoFullName, ct)
               || await sites.RepoBindings.IgnoreQueryFilters().AnyAsync(b => b.TenantId == tenantId && b.RepoFullName == repoFullName, ct);
    }

    /// <summary>A site of the request's workspace (an id from the URL: the tenant filter scopes it).</summary>
    public Task<SiteDeletionResult?> DeleteAsync(Guid siteId, CancellationToken ct) => DeleteAsync(siteId, null, ct);

    /// <summary>
    /// <paramref name="tenantId"/>'s site, for code with no request (an environment deployment,
    /// a workspace purge): the request's tenant filter would find nothing there, and the site
    /// silently stayed. Everything after the lookup is selected by the site's own id.
    /// </summary>
    public async Task<SiteDeletionResult?> DeleteAsync(Guid siteId, Guid? tenantId, CancellationToken ct)
    {
        var site = tenantId is { } owner
            ? await sites.Sites.IgnoreTenantFilter().FirstOrDefaultAsync(s => s.Id == siteId && s.TenantId == owner, ct)
            : await sites.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct);
        if (site is null)
        {
            return null;
        }

        var siteTenant = site.TenantId;
        var repoFullName = site.GitRepoFullName;

        // --- Database ---
        // ExecuteDelete rather than load-then-Remove: a site can have thousands of
        // build rows, and there is nothing to validate per row.
        //
        // Those statements bypass the change tracker, so nothing would record them but the
        // per-statement fallback — three rows saying three tables got shorter. Suppressed in
        // favour of the counts below, which name the site they belonged to.
        using var _ = scope.SuppressBulkCapture();

        await using var tx = await sites.Database.BeginTransactionAsync(ct);
        var builds = await sites.Builds.IgnoreTenantFilter().Where(b => b.SiteId == siteId).ExecuteDeleteAsync(ct);
        var drafts = await sites.Drafts.IgnoreTenantFilter().Where(d => d.SiteId == siteId).ExecuteDeleteAsync(ct);
        await sites.PublishBranches.IgnoreTenantFilter().Where(p => p.SiteId == siteId).ExecuteDeleteAsync(ct);

        // Before the save, so the record commits in the same transaction as the deletion.
        // Declared is null when a tenant purge is walking the tenant's sites; then this is the
        // only description of a named site being destroyed, and it is worth its own record.
        (audit.Declared ?? audit.Record(AuditActions.SiteDeleted))
            .For("site", siteId, site.Name)
            .InTenant(siteTenant)
            .With("builds_deleted", builds)
            .With("drafts_deleted", drafts)
            .With("git_repo", repoFullName);

        sites.Sites.Remove(site);
        await sites.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // Domains and repo grants live in the tenancy schema — a different DbContext, so it
        // cannot join the transaction above without enlisting a distributed one. It gets its
        // own instead, on the same rule tenant deletion sweeps by: a schema is either fully
        // cleaned or untouched.
        //
        // Without it the two statements below autocommit independently, and ExecuteDelete
        // lands before SaveChanges persists the unlinks — so a failure between them revokes
        // the grants while leaving domains pointed at a site row that is already gone, and a
        // failure before both leaves exactly the orphaned repo:{siteId} keys this method
        // exists to clear. Neither half is recoverable through the UI.
        await using var tenancyTx = await tenancy.Database.BeginTransactionAsync(ct);

        // Unlinking rather than deleting: the hostname is the tenant's and stays theirs to
        // point at another site.
        var domains = await tenancy.Domains.IgnoreTenantFilter().Where(d => d.SiteId == siteId).ToListAsync(ct);
        foreach (var domain in domains)
        {
            domain.SiteId = null;
            domain.Branch = null;
            domain.IsPrimary = false;
        }

        // Per-site repo grants (repo:{siteId}:read|write) would otherwise linger in
        // roles as keys the permission catalog no longer lists — invisible in the UI
        // and impossible to remove from it.
        var readKey = PlatformPermissions.RepoRead(siteId);
        var writeKey = PlatformPermissions.RepoWrite(siteId);
        var revoked = await tenancy.TenantRolePermissions.IgnoreTenantFilter()
            .Where(p => p.Permission == readKey || p.Permission == writeKey)
            .ExecuteDeleteAsync(ct);
        await tenancy.SaveChangesAsync(ct);
        await tenancyTx.CommitAsync(ct);

        // --- External systems (best effort) ---
        var prefix = $"{siteTenant}/{siteId}/";
        var objects = 0;
        var storageFailed = false;
        foreach (var bucket in new[] { storageOptions.Value.SitesBucket, storageOptions.Value.BuildLogsBucket })
        {
            try
            {
                objects += await storage.DeletePrefixAsync(bucket, prefix, ct);
            }
            catch (Exception ex)
            {
                storageFailed = true;
                logger.LogError(ex, "Failed deleting {Bucket}/{Prefix} for deleted site {SiteId}.",
                    bucket, prefix, siteId);
            }
        }

        var repoDeleted = false;
        if (!string.IsNullOrWhiteSpace(repoFullName) && !await RepoInUseAsync(siteTenant, repoFullName!, ct))
        {
            repoDeleted = await git.DeleteRepoAsync(repoFullName!, ct);
        }

        // The database is consistent either way, so this is not a failure of the delete — but
        // it leaves the tenant's bytes on a disk the tenant believes was wiped, which someone
        // has to be able to find later.
        if (storageFailed)
        {
            audit.Record(AuditActions.SiteDeleteCleanupFailed)
                .For("site", siteId, site.Name)
                .InTenant(siteTenant)
                .As(AuditCategory.System, AuditSeverity.Warning)
                .Failed("object storage did not accept the prefix delete; artifacts remain")
                .With("prefix", prefix);
        }

        return new SiteDeletionResult(
            siteId, builds, drafts, domains.Count, revoked, objects, repoDeleted, storageFailed);
    }
}
