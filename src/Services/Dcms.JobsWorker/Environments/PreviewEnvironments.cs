using System.Security.Cryptography;
using System.Text;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC4.5: a configuration branch matching the workspace's <see cref="Tenant.PreviewBranches"/>
/// gets an environment of its own. It is a feature environment forked from the first stage's committed
/// state (no data copied), on its own branch <c>preview/&lt;branch&gt;</c>, taking deployments from that
/// branch alone and deploying each checked push of it at once. Deleting the branch deletes it.
/// </summary>
public sealed class PreviewEnvironments(
    TenancyDbContext db, EnvironmentStore environments, EnvironmentMigrator migrator, WorkspaceMembers members,
    TenantDeleter deleter, IAuditRecorder audit, ILogger<PreviewEnvironments> logger)
{
    public const string Prefix = "preview/";

    public static string BranchOf(string branch) => Prefix + branch;

    /// <summary>A valid environment name (1-32 of a-z 0-9 -), the same for the same branch.</summary>
    public static string NameOf(string branch)
    {
        var slug = new string([.. branch.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-')]).Trim('-');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(branch)))[..6];
        return $"pv-{(slug.Length > 22 ? slug[..22].TrimEnd('-') : slug)}-{hash}".Replace("--", "-");
    }

    /// <summary>The branch's preview environment, made now if the workspace wants one and it has none.</summary>
    public async Task<TenantEnvironment?> EnsureAsync(Guid tenantId, string branch, CancellationToken ct)
    {
        if (branch.StartsWith(Prefix, StringComparison.Ordinal) || !BranchPatterns.IsBranchName(branch)) return null;
        string? patterns;
        using (RlsScope.Tenant(tenantId))
        {
            patterns = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.PreviewBranches).FirstOrDefaultAsync(ct);
        }
        if (!BranchPatterns.Matches(patterns, branch)) return null;
        environments.Evict(tenantId);
        var all = await environments.ListAsync(tenantId, ct);
        if (all.Any(e => e.BranchName == branch)) return null;
        if (all.FirstOrDefault(e => e.BranchName == BranchOf(branch)) is { } existing) return existing;
        var source = all.Where(e => e.Purpose == EnvironmentPurpose.Stage && e.HeadCommit is not null).MinBy(e => e.Order)
                     ?? all.Single(e => e.IsProduction);
        string? identifier;
        using (RlsScope.Tenant(tenantId))
        {
            identifier = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.Identifier).FirstOrDefaultAsync(ct);
        }
        if (identifier is null || await Dcms.AdminApi.Tenancy.RealmNames.TakenAsync(db, Dcms.AdminApi.Tenancy.RealmNames.Of(identifier, NameOf(branch)), ct))
        {
            logger.LogWarning("No preview environment for {Branch} in workspace {Tenant}: another workspace's sign-in realm has its name.", branch, tenantId);
            return null;
        }
        var created = new TenantEnvironment
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Name = NameOf(branch), Order = source.Order,
            Purpose = EnvironmentPurpose.Feature, ForkedFrom = source.Id, PromotesFrom = [],
            Branch = BranchOf(branch), BranchSources = branch, AutoDeployFrom = branch,
        };
        using (RlsScope.Tenant(tenantId))
        {
            db.Environments.Add(created);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another push of the same branch made it first.
                db.ChangeTracker.Clear();
                environments.Evict(tenantId);
                return (await environments.ListAsync(tenantId, ct)).FirstOrDefault(e => e.BranchName == BranchOf(branch));
            }
        }
        environments.Evict(tenantId);
        try
        {
            await members.SeedAsync(created, source, ct);
            await EnvironmentLock.RunAsync(db, created.Id, ct, async () =>
            {
                await migrator.CopyAsync(created, source, ct);
                return true;
            });
            using (RlsScope.Tenant(tenantId))
            {
                await db.Environments.IgnoreTenantFilter().Where(e => e.TenantId == tenantId && e.Id == created.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.ReadyAt, DateTimeOffset.UtcNow), ct);
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogWarning(failure, "Preview environment for {Branch} could not be set up; removing it.", branch);
            await deleter.DeleteEnvironmentAsync(tenantId, created.Id, CancellationToken.None);
            environments.Evict(tenantId);
            throw;
        }
        audit.Record(AuditActions.EnvironmentCreated).InTenant(tenantId)
            .For("environment", created.Id, created.Name).With("from", source.Name).With("preview", branch);
        await audit.FlushAsync(ct);
        environments.Evict(tenantId);
        return (await environments.ListAsync(tenantId, ct)).First(e => e.Id == created.Id);
    }

    /// <summary>Deletes the branch's preview environment, if it has one.</summary>
    public async Task<bool> RemoveAsync(Guid tenantId, string branch, CancellationToken ct)
    {
        environments.Evict(tenantId);
        if ((await environments.ListAsync(tenantId, ct)).FirstOrDefault(e => e.BranchName == BranchOf(branch) && e.Purpose == EnvironmentPurpose.Feature)
            is not { } preview)
        {
            return false;
        }
        // shortcut: the preview/<branch> branch stays in the configuration repository as a record; prune by hand if it ever matters.
        await deleter.DeleteEnvironmentAsync(tenantId, preview.Id, ct);
        environments.Evict(tenantId);
        return true;
    }
}
