using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Audit;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0045 part 2: what writes a configuration or solution repository runs here, one job per
/// request, under the lock of the environment it changes. The routes check and enqueue; the
/// console follows the job.
/// </summary>
internal static class SolutionJobViews
{
    /// <summary>The job's environment as <paramref name="solution"/> (null: main) holds it.</summary>
    public static async Task<TenantEnvironment> ViewAsync(this EnvironmentMigrator migrator, EnvironmentStore environments, IJobContext context, Guid? solution)
    {
        var target = await environments.JobTargetAsync(context);
        try
        {
            return await migrator.SolutionViewAsync(target, solution, context.Cancellation);
        }
        catch (EnvironmentMigrationException ex)
        {
            throw new JobFailedException(ex.Key, ex.Detail);
        }
    }

    /// <summary>What the job did, in the audit log, in the job's tenant and environment.</summary>
    public static async Task AuditAsync(this IAuditRecorder audit, string action, TenantEnvironment where, string type, Guid id, string? name,
        CancellationToken ct, params (string Key, object? Value)[] details)
    {
        var entry = audit.Record(action).InTenant(where.TenantId).With("environment", where.Name).For(type, id, name);
        foreach (var (key, value) in details) entry.With(key, value);
        await audit.FlushAsync(ct);
    }

    public static async Task<Solution> SolutionAsync(this TenancyDbContext db, Guid tenantId, Guid id, CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(tenantId);
        return await db.Solutions.IgnoreTenantFilter().AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct)
               ?? throw new JobFailedException("environments.errors.noSuchSolution", id.ToString());
    }
}

/// <summary>Commits the environment's changes onto its branch (ADR 0044 GC1.4).</summary>
public sealed class EnvironmentCommitJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<EnvironmentCommitPayload>
{
    public const string Kind = SolutionJobKinds.Commit;

    public async Task<object?> RunAsync(EnvironmentCommitPayload payload, IJobContext context)
    {
        var view = await migrator.ViewAsync(environments, context, payload.Solution);
        var migration = await EnvironmentLock.RunAsync(db, view.Id, context.Cancellation, () =>
            migrator.CutAsync(view, payload.Name, payload.Description, payload.By, payload.Email, context.Cancellation,
                payload.Changes?.ToHashSet(StringComparer.Ordinal)))
            ?? throw new JobFailedException("environments.errors.nothingToCommit");
        await audit.AuditAsync(AuditActions.EnvironmentMigrationCreated, view, "environment_migration", migration.MigrationId, migration.Name,
            context.Cancellation, ("changes", EnvironmentMigrator.Changes(migration).Count), ("solution", payload.Solution));
        return new
        {
            migrationId = migration.MigrationId,
            name = migration.Name,
            commit = migration.CommitSha,
            changes = EnvironmentMigrator.Changes(migration).Select(c => new { id = c.Id, kind = c.Kind, key = c.Key }),
        };
    }
}

/// <summary>Takes back the last commit made here, before anyone deployed it.</summary>
public sealed class EnvironmentWithdrawJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<EnvironmentWithdrawPayload>
{
    public const string Kind = SolutionJobKinds.Withdraw;

    public async Task<object?> RunAsync(EnvironmentWithdrawPayload payload, IJobContext context)
    {
        var view = await migrator.ViewAsync(environments, context, payload.Solution);
        await EnvironmentLock.RunAsync(db, view.Id, context.Cancellation, async () =>
        {
            await migrator.WithdrawAsync(view, payload.MigrationId, context.Cancellation);
            return 0;
        });
        await audit.AuditAsync(AuditActions.EnvironmentMigrationWithdrawn, view, "environment_migration", payload.MigrationId, null,
            context.Cancellation, ("solution", payload.Solution));
        return new { migrationId = payload.MigrationId };
    }
}

/// <summary>Makes a solution, with its repository, and installs it in the job's environment.</summary>
public sealed class SolutionCreateJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<SolutionCreatePayload>
{
    public const string Kind = SolutionJobKinds.Create;

    public async Task<object?> RunAsync(SolutionCreatePayload payload, IJobContext context)
    {
        var target = await environments.JobTargetAsync(context);
        var solution = await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, () =>
            migrator.CreateSolutionAsync(target, payload.UniqueName, payload.DisplayName, payload.Description, context.Cancellation,
                payload.Id, payload.PublisherId));
        environments.Evict(target.TenantId);
        await audit.AuditAsync(AuditActions.SolutionCreated, target, "solution", solution.Id, solution.UniqueName, context.Cancellation,
            ("repository", solution.RepoFullName));
        return new { id = solution.Id, repository = solution.RepoFullName };
    }
}

/// <summary>Installs a solution, empty, in the job's environment.</summary>
public sealed class SolutionInstallJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<SolutionInstallPayload>
{
    public const string Kind = SolutionJobKinds.Install;

    public async Task<object?> RunAsync(SolutionInstallPayload payload, IJobContext context)
    {
        var target = await environments.JobTargetAsync(context);
        var solution = await db.SolutionAsync(target.TenantId, payload.Solution, context.Cancellation);
        await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, () => migrator.InstallAsync(solution, target, context.Cancellation));
        environments.Evict(target.TenantId);
        await audit.AuditAsync(AuditActions.SolutionInstalled, target, "solution", solution.Id, solution.UniqueName, context.Cancellation);
        return new { solutionId = solution.Id };
    }
}

/// <summary>Moves items of the job's environment into a solution: a commit in each repository they leave and join.</summary>
public sealed class SolutionMoveJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<SolutionMovePayload>
{
    public const string Kind = SolutionJobKinds.Move;

    public async Task<object?> RunAsync(SolutionMovePayload payload, IJobContext context)
    {
        var target = await environments.JobTargetAsync(context);
        var moved = 0;
        await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, async () =>
        {
            foreach (var item in payload.Items)
            {
                var slash = item.IndexOf('/');
                if (slash <= 0) throw new JobFailedException("environments.errors.noSuchItem", item);
                await migrator.MoveAsync(target, item[..slash], item[(slash + 1)..], payload.Solution, payload.By, context.Cancellation);
                await context.ReportAsync(++moved, payload.Items.Count);
            }
            return moved;
        });
        await audit.AuditAsync(AuditActions.SolutionItemMoved, target, "solution", payload.Solution, null, context.Cancellation, ("items", payload.Items));
        return new { moved };
    }
}

/// <summary>
/// Starts a change (part 2): the branch, at the job's environment's head of the solution, then its
/// preview environment if asked for. Later pushes to the branch are checked, and previewed there.
/// </summary>
public sealed class SolutionStartChangeJob(
    EnvironmentMigrator migrator, EnvironmentStore environments, Config.ConfigRepository repository, PreviewEnvironments previews, IAuditRecorder audit)
    : IJobHandler<SolutionStartChangePayload>
{
    public const string Kind = SolutionJobKinds.StartChange;

    public async Task<object?> RunAsync(SolutionStartChangePayload payload, IJobContext context)
    {
        var ct = context.Cancellation;
        var view = await migrator.ViewAsync(environments, context, payload.Solution);
        if (view.HeadCommit is null) throw new JobFailedException("environments.errors.notInGit");
        await context.ReportAsync(0, 2, "jobs.stages.branching");
        await using (var git = repository.Open(await migrator.RepoNameAsync(view, ct)))
        {
            // With lease on nothing: a branch already there is never moved.
            if (!await git.PushAsync(payload.Branch, view.HeadCommit, null, ct)) throw new JobFailedException("environments.errors.branchExists", payload.Branch);
        }
        TenantEnvironment? preview = null;
        if (payload.Preview)
        {
            await context.ReportAsync(1, 2, "jobs.stages.previewing");
            var environment = await environments.JobTargetAsync(context);
            preview = await previews.EnsureAsync(view.TenantId, payload.Branch, ct, view.Solution, environment)
                      ?? throw new JobFailedException("environments.errors.noPreview", payload.Branch);
        }
        await audit.AuditAsync(AuditActions.SolutionChangeStarted, view, "solution", payload.Solution, view.Solution?.UniqueName, ct,
            ("branch", payload.Branch), ("preview", preview?.Name));
        await context.ReportAsync(2, 2, "jobs.stages.solutionDone");
        return new { branch = payload.Branch, preview = preview?.Name };
    }
}

/// <summary>Makes a version of a solution from the job's environment: package kept, commit tagged, version recorded.</summary>
public sealed class SolutionVersionJob(
    EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, SolutionPackages packages, IAuditRecorder audit)
    : IJobHandler<SolutionVersionPayload>
{
    public const string Kind = SolutionJobKinds.Version;

    public async Task<object?> RunAsync(SolutionVersionPayload payload, IJobContext context)
    {
        var view = await migrator.ViewAsync(environments, context, payload.Solution);
        var version = await EnvironmentLock.RunAsync(db, view.Id, context.Cancellation, () =>
            packages.MakeVersionAsync(view, payload.Version, payload.Notes, payload.By, context.Cancellation));
        await audit.AuditAsync(AuditActions.SolutionPackaged, view, "solution", payload.Solution, view.Solution!.UniqueName, context.Cancellation,
            ("version", version.Version), ("commit", version.CommitSha));
        return new { solutionId = payload.Solution, version = version.Version, commit = version.CommitSha, size = version.Size };
    }
}

/// <summary>
/// ADR 0048: what an environment holds itself, as a new solution and its first version, ready to
/// download or publish: the steps a person would take one by one, as one job.
/// </summary>
public sealed class SolutionExportEnvironmentJob(
    EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, SolutionPackages packages, IAuditRecorder audit)
    : IJobHandler<SolutionExportEnvironmentPayload>
{
    public const string Kind = SolutionJobKinds.ExportEnvironment;

    public async Task<object?> RunAsync(SolutionExportEnvironmentPayload payload, IJobContext context)
    {
        var ct = context.Cancellation;
        var target = await environments.JobTargetAsync(context);
        var (solution, version) = await EnvironmentLock.RunAsync(db, target.Id, ct, async () =>
        {
            var items = payload.Items ?? [.. (await migrator.ExportAsync(target, ct))
                .SelectMany(k => k.Value.Where(i => !EnvironmentMigrator.IsSystemItem(k.Key, i.Value.Value)).Select(i => $"{k.Key}/{i.Key}"))];
            if (items.Count == 0) throw new JobFailedException("environments.errors.nothingToExport", target.Name);
            await context.ReportAsync(0, items.Count + 2, "jobs.stages.solutionCreate");
            var solution = await migrator.CreateSolutionAsync(target, payload.UniqueName, payload.DisplayName, null, ct, payload.Id, payload.PublisherId);
            var done = 0;
            foreach (var item in items)
            {
                var slash = item.IndexOf('/');
                if (slash <= 0) throw new JobFailedException("environments.errors.noSuchItem", item);
                await migrator.MoveAsync(target, item[..slash], item[(slash + 1)..], solution.Id, payload.Email, ct);
                await context.ReportAsync(++done, items.Count + 2, "jobs.stages.solutionMove");
            }
            var view = await migrator.SolutionViewAsync(target, solution.Id, ct);
            await migrator.CutAsync(view, $"Exported from {target.Name}", null, payload.By, payload.Email, ct);
            view = await migrator.SolutionViewAsync(target, solution.Id, ct);
            await context.ReportAsync(items.Count + 1, items.Count + 2, "jobs.stages.solutionPackage");
            return (solution, await packages.MakeVersionAsync(view, payload.Version, payload.Notes, payload.By, ct));
        });
        environments.Evict(target.TenantId);
        await audit.AuditAsync(AuditActions.SolutionCreated, target, "solution", solution.Id, solution.UniqueName, ct,
            ("repository", solution.RepoFullName), ("exportedFrom", target.Name), ("version", version.Version));
        return new { solutionId = solution.Id, name = solution.UniqueName, version = version.Version };
    }
}

/// <summary>
/// Imports a package into the job's environment and deploys it there: readied (solution, branch,
/// code, values), then applied by the deployment job's own code, then recorded as a version with
/// its file kept.
/// </summary>
public sealed class SolutionImportJob(
    TenancyDbContext db, EnvironmentStore environments, SolutionPackages packages, SolutionFiles files, SolutionCatalog catalog,
    EnvironmentApplyJob apply, IAuditRecorder audit) : IJobHandler<SolutionImportPayload>
{
    public const string Kind = SolutionJobKinds.Import;

    public async Task<object?> RunAsync(SolutionImportPayload payload, IJobContext context)
    {
        var ct = context.Cancellation;
        var target = await environments.JobTargetAsync(context);
        var path = Path.Combine(Path.GetTempPath(), $"dcms-import-{Guid.NewGuid():N}.zip");
        try
        {
            await context.ReportAsync(0, 3, "jobs.stages.solutionRead");
            await using (var source = await OpenAsync(target.TenantId, payload.Source, ct)
                                      ?? throw new JobFailedException("environments.errors.packageGone"))
            await using (var copy = File.Create(path))
            {
                await source.CopyToAsync(copy, ct);
            }

            await context.ReportAsync(1, 3, "jobs.stages.solutionPrepare");
            SolutionPackages.Deployment deployment;
            SolutionManifest manifest;
            string tip;
            await using (var package = await packages.OpenAsync(File.OpenRead(path), ct))
            {
                (manifest, tip) = (package.Manifest, package.Tip);
                deployment = await EnvironmentLock.RunAsync(db, target.Id, ct, () =>
                    packages.ImportAsync(target, package, payload.Choices, new EnvironmentApplier(payload.By, payload.IsSuperAdmin), ct));
            }

            await context.ReportAsync(2, 3, "jobs.stages.solutionDeploy");
            var solutionId = deployment.Target.Solution!.Id;
            try
            {
                // The decisions made on the plan settle what the review would otherwise stop at (ADR 0048).
                await apply.RunAsync(new EnvironmentApplyPayload(Guid.Empty, deployment.UpTo ?? Guid.Empty, deployment.Resolutions ?? [], payload.By, payload.IsSuperAdmin,
                    deployment.Branch, solutionId, new PackageStep(deployment.Version, deployment.Managed)), context);
            }
            catch when (deployment.Created)
            {
                await packages.AbandonAsync(target, solutionId, CancellationToken.None);
                throw;
            }

            var version = deployment.Version!;
            var key = SolutionFiles.VersionKey(target.TenantId, solutionId, version);
            var (size, sha) = await files.PutFileAsync(key, path, ct);
            await packages.RecordVersionAsync(target.TenantId, solutionId, version, tip,
                payload.Source.CatalogName is null ? SolutionVersion.Imported : SolutionVersion.Catalogue, payload.By, ct, notes: manifest.Notes, package: (key, size, sha));
            if (payload.Source.UploadId is { } upload) await files.DeleteAsync(SolutionFiles.UploadKey(target.TenantId, upload), ct);
            await audit.AuditAsync(payload.Source.CatalogName is null ? AuditActions.SolutionImported : AuditActions.SolutionInstalledFromCatalog,
                target, "solution", solutionId, manifest.UniqueName, ct, ("version", version), ("managed", payload.Choices.Managed));
            await context.ReportAsync(3, 3, "jobs.stages.solutionDone");
            return new { solutionId, version, name = manifest.UniqueName };
        }
        catch (EnvironmentMigrationException ex)
        {
            throw new JobFailedException(ex.Key, ex.Detail);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task<Stream?> OpenAsync(Guid tenantId, PackageSource source, CancellationToken ct) => source switch
    {
        { UploadId: { } upload } => await files.OpenAsync(SolutionFiles.UploadKey(tenantId, upload), ct),
        { CatalogName: { } name, CatalogVersion: { } version } => await catalog.OpenAsync(name, version, ct),
        _ => null,
    };
}

/// <summary>Removes a solution and what it holds from the job's environment, as a deployment.</summary>
public sealed class SolutionUninstallJob(
    EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, SolutionPackages packages, EnvironmentApplyJob apply,
    IAuditRecorder audit) : IJobHandler<SolutionUninstallPayload>
{
    public const string Kind = SolutionJobKinds.Uninstall;

    public async Task<object?> RunAsync(SolutionUninstallPayload payload, IJobContext context)
    {
        var view = await migrator.ViewAsync(environments, context, payload.Solution);
        var deployment = await EnvironmentLock.RunAsync(db, view.Id, context.Cancellation, () =>
            packages.UninstallAsync(view, payload.ConfirmRemovals, context.Cancellation));
        await apply.RunAsync(new EnvironmentApplyPayload(Guid.Empty, deployment.UpTo ?? Guid.Empty, [], payload.By, payload.IsSuperAdmin,
            deployment.Branch, payload.Solution, new PackageStep(null, false)), context);
        await audit.AuditAsync(AuditActions.SolutionUninstalled, view, "solution", payload.Solution, view.Solution!.UniqueName, context.Cancellation);
        return new { solutionId = payload.Solution };
    }
}

/// <summary>
/// Deletes a solution installed nowhere (checked again here): its versions' rows and files go, its
/// repository is archived rather than deleted, so its history can still be read and restored.
/// </summary>
public sealed class SolutionDeleteJob(
    TenancyDbContext db, EnvironmentStore environments, Sites.Git.ForgejoClient forgejo, SolutionFiles files, Dcms.Shared.Storage.IObjectStorage storage,
    IAuditRecorder audit) : IJobHandler<SolutionDeletePayload>
{
    public const string Kind = SolutionJobKinds.Delete;

    public async Task<object?> RunAsync(SolutionDeletePayload payload, IJobContext context)
    {
        var ct = context.Cancellation;
        var target = await environments.JobTargetAsync(context);
        var solution = await db.SolutionAsync(target.TenantId, payload.Solution, ct);
        foreach (var environment in await environments.ListAsync(target.TenantId, ct))
        {
            using var rls = environment.Scope();
            if (await db.SolutionEnvironments.IgnoreTenantFilter().AnyAsync(s => s.EnvironmentId == environment.Id && s.SolutionId == solution.Id, ct))
            {
                throw new JobFailedException("environments.errors.solutionStillInstalled", environment.Name);
            }
        }
        if (solution.RepoFullName?.Split('/') is [var org, var name] && await forgejo.GetRepoAsync(org, name, ct) is not null)
        {
            await forgejo.ArchiveRepoAsync(org, name, ct);
        }
        await storage.DeletePrefixAsync(files.Bucket, $"{SolutionFiles.TenantPrefix(target.TenantId)}versions/{solution.Id}/", ct);
        using (RlsScope.Tenant(target.TenantId))
        {
            db.SolutionVersions.RemoveRange(await db.SolutionVersions.IgnoreTenantFilter().Where(v => v.TenantId == target.TenantId && v.SolutionId == solution.Id).ToListAsync(ct));
            db.Solutions.Remove(await db.Solutions.IgnoreTenantFilter().FirstAsync(s => s.TenantId == target.TenantId && s.Id == solution.Id, ct));
            await db.SaveChangesAsync(ct);
        }
        environments.Evict(target.TenantId);
        await audit.AuditAsync(AuditActions.SolutionDeleted, target, "solution", solution.Id, solution.UniqueName, ct, ("repository", solution.RepoFullName));
        return new { solutionId = solution.Id };
    }
}

/// <summary>
/// Publishes a version a workspace keeps to the platform catalogue: the very file the version job
/// made, read and checked as any published package is. Started from the platform console.
/// </summary>
public sealed class SolutionCatalogPublishJob(TenancyDbContext db, SolutionFiles files, SolutionCatalog catalog, IAuditRecorder audit)
    : IJobHandler<SolutionCatalogPublishPayload>
{
    public const string Kind = SolutionJobKinds.CatalogPublish;

    public async Task<object?> RunAsync(SolutionCatalogPublishPayload payload, IJobContext context)
    {
        var ct = context.Cancellation;
        string? key;
        using (RlsScope.Tenant(payload.TenantId))
        {
            key = await db.SolutionVersions.IgnoreTenantFilter().AsNoTracking()
                .Where(v => v.TenantId == payload.TenantId && v.SolutionId == payload.Solution && v.Version == payload.Version)
                .Select(v => v.PackageKey).FirstOrDefaultAsync(ct);
        }
        await using var stream = (key is null ? null : await files.OpenAsync(key, ct))
                                 ?? throw new JobFailedException("environments.errors.packageGone", payload.Version);
        SolutionCatalog.Entry entry;
        try
        {
            entry = await catalog.PublishAsync(stream, ct);
        }
        catch (EnvironmentMigrationException ex)
        {
            throw new JobFailedException(ex.Key, ex.Detail);
        }
        audit.Record(AuditActions.PlatformSolutionPublished).Platform().For("solution", entry.Id, entry.UniqueName)
            .With("version", entry.Version).With("from_workspace", payload.TenantId);
        await audit.FlushAsync(ct);
        return new { name = entry.UniqueName, version = entry.Version };
    }
}

/// <summary>Hourly: import uploads nobody imported go after a day; the catalogue S6 kept in the sites bucket moves over once.</summary>
public sealed class SolutionSweepJob(SolutionFiles files, SolutionCatalog catalog, ILogger<SolutionSweepJob> logger) : IJobHandler<RecurringTick>
{
    public const string Kind = SolutionJobKinds.Sweep;

    public async Task<object?> RunAsync(RecurringTick tick, IJobContext context)
    {
        var moved = await catalog.MoveLegacyAsync(context.Cancellation);
        var swept = await files.SweepUploadsAsync(DateTimeOffset.UtcNow, context.Cancellation);
        if (moved + swept > 0) logger.LogInformation("Solution files: {Moved} catalogue objects moved, {Swept} stale uploads deleted.", moved, swept);
        return new { moved, swept };
    }
}
