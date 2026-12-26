using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Gives a new environment its source's configuration (ADR 0026: "copy configuration from"), and
/// the data scopes ticked. All or nothing: a copy that stops partway is no environment to work in,
/// so it is deleted again and the job says on what it stopped.
/// </summary>
public sealed class EnvironmentCopyJob(
    EnvironmentMigrator migrator, EnvironmentDuplicator duplicator, TenancyDbContext db, EnvironmentStore environments,
    Tenancy.TenantDeleter deleter, Dcms.Shared.Audit.AuditScope audit, ILogger<EnvironmentCopyJob> logger)
    : IJobHandler<EnvironmentCopyPayload>
{
    public const string Kind = EnvironmentJobKinds.Copy;

    public async Task<object?> RunAsync(EnvironmentCopyPayload payload, IJobContext context)
    {
        var (target, source) = await environments.JobPairAsync(context, payload.Source);
        if (payload.Empty)
        {
            // An empty environment is open already: only its branch is made, nothing closes it meanwhile.
            await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, async () =>
            {
                await migrator.StartEmptyAsync(target, source, context.Cancellation);
                return true;
            });
            environments.Evict(target.TenantId);
            return new { branch = target.BranchName };
        }
        var scopes = payload.Data ?? [];
        Dictionary<string, int> copied = [];
        var log = EnvironmentSetupLog.Start(db, audit, target, context, migrator.KindNames, scopes);
        try
        {
            await log.WriteAsync(ready: false);
            await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, async () =>
            {
                await migrator.CopyAsync(target, source, context.Cancellation, log.KindAsync);
                copied = await duplicator.CopyAsync(target, source, scopes, log.ScopeAsync, context.Cancellation);
                return true;
            });
            // Everything is in: the environment opens.
            await log.WriteAsync(ready: true);
            environments.Evict(target.TenantId);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // The innermost error: a database layer wraps the real one ("No space left on device")
            // in "an exception ... likely due to a transient failure", which says nothing.
            var reason = failure is JobFailedException f ? f.Detail ?? f.ErrorKey : failure.GetBaseException().Message;
            try
            {
                await deleter.DeleteEnvironmentAsync(target.TenantId, target.Id, CancellationToken.None);
                environments.Evict(target.TenantId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Environment {Environment}, whose copy failed, could not be deleted; it stays.", target.Id);
                throw new JobFailedException("environments.errors.copyLeft", reason, failure);
            }
            throw new JobFailedException("environments.errors.copyRemoved", reason, failure);
        }
        return new { copied };
    }
}

/// <summary>
/// Applies a reviewed deployment into the job's environment (ADR 0026). One at a time per environment:
/// two applies racing would each read the target as the other had not changed it.
/// </summary>
public sealed class EnvironmentApplyJob(
    EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit,
    Tenancy.TenantDeleter deleter, SolutionPackages packages, PreviewEnvironments previews, ILogger<EnvironmentApplyJob> logger)
    : IJobHandler<EnvironmentApplyPayload>
{
    public const string Kind = EnvironmentJobKinds.Apply;

    public async Task<object?> RunAsync(EnvironmentApplyPayload payload, IJobContext context)
    {
        var (target, source) = payload.Branch is { Length: > 0 } || payload.Version is { Length: > 0 }
            ? await BranchPairAsync(context, payload.Branch, payload.Version, payload.Solution, payload.Package is not null)
            : await SolutionPairAsync(await environments.JobPairAsync(context, payload.Source), payload.Solution, context.Cancellation);
        // ADR 0048: each lane has its own repository; a deployment never crosses from one to another.
        if (payload.Package is null && payload.Branch is not { Length: > 0 } && payload.Version is not { Length: > 0 } && source.Lane != target.Lane)
        {
            throw new JobFailedException("environments.errors.crossLane", source.Name);
        }
        var applied = await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, async () =>
        {
            // A package with nothing to change here (UpTo empty) is only recorded.
            var done = payload.UpTo == Guid.Empty && payload.Package is not null
                ? 0
                : await migrator.ApplyAsync(target, source, payload.UpTo, payload.Resolutions,
                    new EnvironmentApplier(payload.AppliedBy, payload.IsSuperAdmin), context.Cancellation);
            if (payload.Package is { } package) await packages.FinishAsync(target, package.Version, package.Managed, context.Cancellation);
            return done;
        });
        audit.Record(AuditActions.EnvironmentMigrationApplied)
            .InTenant(target.TenantId)
            .With("environment", target.Name)
            .For("environment_migration", payload.UpTo, null)
            .With("source", payload.Source)
            .With("migrations", applied)
            .With("resolutions", payload.Resolutions);
        await audit.FlushAsync(context.Cancellation);
        // A feature environment goes when its main merged; a solution's deployment decides nothing about it.
        var deleted = payload.Solution is null && await DeleteMergedFeatureAsync(target, source, context.Cancellation);
        // Part 2: a branch deployed whole somewhere else is merged; its preview has done its work.
        var previewRemoved = payload.Branch is { Length: > 0 } branch && payload.Package is null && !PreviewEnvironments.IsPreviewOf(target, branch)
            && (await migrator.PendingAsync(target, source, context.Cancellation)).Count == 0
            && await previews.RemoveAsync(target.TenantId, branch, context.Cancellation, target.Solution);
        return new { applied, deleted, previewRemoved };
    }

    /// <summary>ADR 0045: both environments as <paramref name="solution"/> holds them; refused when either does not hold it.</summary>
    private async Task<(TenantEnvironment, TenantEnvironment)> SolutionPairAsync(
        (TenantEnvironment Target, TenantEnvironment Source) pair, Guid? solution, CancellationToken ct)
    {
        try
        {
            return (await migrator.SolutionViewAsync(pair.Target, solution, ct), await migrator.SolutionViewAsync(pair.Source, solution, ct));
        }
        catch (EnvironmentMigrationException ex)
        {
            throw new JobFailedException(ex.Key, ex.Detail);
        }
    }

    /// <summary>A configuration branch as the source, checked again now: it may have moved since it was asked for.</summary>
    private async Task<(TenantEnvironment, TenantEnvironment)> BranchPairAsync(IJobContext context, string? branch, string? version, Guid? solution, bool package)
    {
        try
        {
            var target = await migrator.SolutionViewAsync(await environments.JobTargetAsync(context), solution, context.Cancellation);
            return (target, version is { Length: > 0 }
                ? await migrator.VersionSourceAsync(target, version, context.Cancellation)
                : await migrator.BranchSourceAsync(target, branch!, context.Cancellation, package));
        }
        catch (EnvironmentMigrationException ex)
        {
            throw new JobFailedException(ex.Key, ex.Detail);
        }
    }

    /// <summary>
    /// A feature environment set to go once merged, when nothing it cut is left to deploy here.
    /// After the deployment is recorded: a deletion that fails leaves the feature, not the merge, undone.
    /// </summary>
    private async Task<bool> DeleteMergedFeatureAsync(TenantEnvironment target, TenantEnvironment source, CancellationToken ct)
    {
        if (source is not { ForkedFrom: { } forkedFrom, DeleteWhenMerged: true } || forkedFrom != target.Id
            || (await migrator.PendingAsync(target, source, ct)).Count > 0)
        {
            return false;
        }
        try
        {
            await deleter.DeleteEnvironmentAsync(source.TenantId, source.Id, ct);
            environments.Evict(source.TenantId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Merged feature environment {Source} could not be deleted; it stays.", source.Id);
            return false;
        }

    }
}

/// <summary>Reverts the environment's last migration, as reviewed.</summary>
public sealed class EnvironmentRollbackJob(EnvironmentMigrator migrator, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<EnvironmentRollbackPayload>
{
    public const string Kind = EnvironmentJobKinds.Rollback;

    public async Task<object?> RunAsync(EnvironmentRollbackPayload payload, IJobContext context)
    {
        var target = await migrator.SolutionViewAsync(await environments.JobTargetAsync(context), payload.Solution, context.Cancellation);
        var row = await EnvironmentLock.RunAsync(db, target.Id, context.Cancellation, () =>
            migrator.RollbackAsync(target, payload.MigrationId, payload.Resolutions,
                new EnvironmentApplier(payload.By, payload.IsSuperAdmin), context.Cancellation));
        audit.Record(AuditActions.EnvironmentMigrationRolledBack)
            .InTenant(target.TenantId)
            .With("environment", target.Name)
            .For("environment_migration", payload.MigrationId, row.Name)
            .With("resolutions", payload.Resolutions);
        await audit.FlushAsync(context.Cancellation);
        return null;
    }
}

/// <summary>
/// Moves the workspace's configuration into its configuration repository (ADR 0044 GC1.3), every
/// environment's lock held throughout: a deployment landing halfway would be lost from the history.
/// </summary>
public sealed class EnvironmentGitConvertJob(
    EnvironmentMigrator migrator, Config.ConfigRepository repository, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit,
    Dcms.AdminApi.Sites.Git.RepoAccessReconciler repoAccess, SolutionCatalog catalog, SolutionPackages packages)
    : IJobHandler<EnvironmentGitConvertPayload>
{
    public const string Kind = EnvironmentJobKinds.GitConvert;

    public async Task<object?> RunAsync(EnvironmentGitConvertPayload payload, IJobContext context)
    {
        var tenantId = context.TenantId!.Value;
        environments.Evict(tenantId);
        var all = await environments.ListAsync(tenantId, context.Cancellation);
        var converted = await EnvironmentLock.RunAllAsync(db, [.. all.Select(e => e.Id)],
            () => migrator.ConvertAsync(tenantId, repository, context.Cancellation), context.Cancellation);
        environments.Evict(tenantId);
        if (converted)
        {
            audit.Record(AuditActions.EnvironmentsConverted).InTenant(tenantId).With("environments", all.Count);
            await audit.FlushAsync(context.Cancellation);
            // GC4.2: the new configuration repository opens to who works with environments.
            await repoAccess.ReconcileMembersAsync(tenantId, context.Cancellation);
        }
        var installed = await InstallAsync(tenantId, payload.Solutions ?? [], context.Cancellation);
        return new { converted, installed };
    }

    /// <summary>
    /// ADR 0045 S6: the catalogue solutions a new workspace starts with, into production, managed,
    /// as the platform: one that is there already (a retry) is skipped. Nobody is there to answer:
    /// its makers' defaults are taken, and one that needs more is named once the rest are in.
    /// </summary>
    private async Task<int> InstallAsync(Guid tenantId, List<CatalogPick> picks, CancellationToken ct)
    {
        var installed = 0;
        JobFailedException? refused = null;
        foreach (var pick in picks)
        {
            try
            {
                if (await InstallAsync(tenantId, pick, ct)) installed++;
            }
            catch (EnvironmentMigrationException ex)
            {
                refused ??= new JobFailedException(ex.Key, $"{pick.Name} {pick.Version}: {ex.Detail}");
            }
        }
        return refused is null ? installed : throw refused;
    }

    private async Task<bool> InstallAsync(Guid tenantId, CatalogPick pick, CancellationToken ct)
    {
        environments.Evict(tenantId);
        var production = (await environments.GetAsync(tenantId, tenantId, ct))!;
        await using var file = await catalog.OpenAsync(pick.Name, pick.Version, ct)
                               ?? throw new EnvironmentMigrationException("environments.errors.packageGone");
        await using var package = await packages.OpenAsync(file, ct);
        var plan = await packages.PlanAsync(production, package, ct);
        if (plan.Installed == package.Manifest.Version) return false;
        var applier = new EnvironmentApplier(null, true);
        var defaults = plan.Variables.Where(v => v.Default is not null).ToDictionary(v => v.Name, v => v.Default!, StringComparer.Ordinal);
        var deployment = await packages.ImportAsync(production, package, new SolutionPackages.ImportChoices(Variables: defaults, ConfirmRemovals: true), applier, ct);
        await EnvironmentLock.RunAsync(db, production.Id, ct, async () =>
        {
            if (deployment.UpTo is { } upTo)
            {
                await migrator.ApplyAsync(deployment.Target, await migrator.BranchSourceAsync(deployment.Target, deployment.Branch, ct, package: true),
                    upTo, new Dictionary<string, string>(), applier, ct);
            }
            await packages.FinishAsync(deployment.Target, deployment.Version, deployment.Managed, ct);
            return 0;
        });
        await packages.RecordVersionAsync(tenantId, deployment.Target.Solution!.Id, deployment.Version!, package.Tip, SolutionVersion.Catalogue, null, ct);
        audit.Record(AuditActions.SolutionInstalledFromCatalog).InTenant(tenantId)
            .For("solution", deployment.Target.Solution!.Id, package.Manifest.UniqueName).With("version", package.Manifest.Version);
        await audit.FlushAsync(ct);
        return true;
    }
}

/// <summary>
/// ADR 0044 GC3.5: the workspace's per-environment code repositories become one per site and app
/// (<see cref="Config.CodeRepoUnifier"/>), every environment's lock held: no deployment moves code meanwhile.
/// </summary>
public sealed class CodeUnifyJob(Config.CodeRepoUnifier unifier, TenancyDbContext db, EnvironmentStore environments, IAuditRecorder audit)
    : IJobHandler<CodeUnifyPayload>
{
    public const string Kind = EnvironmentJobKinds.UnifyCode;

    public async Task<object?> RunAsync(CodeUnifyPayload payload, IJobContext context)
    {
        var tenantId = context.TenantId!.Value;
        var all = await environments.ListAsync(tenantId, context.Cancellation);
        var unified = await EnvironmentLock.RunAllAsync(db, [.. all.Select(e => e.Id)],
            () => unifier.UnifyAsync(tenantId, context.Cancellation), context.Cancellation);
        if (unified)
        {
            audit.Record(AuditActions.CodeReposUnified).InTenant(tenantId).With("environments", all.Count);
            await audit.FlushAsync(context.Cancellation);
        }
        return new { unified };
    }
}

/// <summary>
/// ADR 0044 GC4.1: one commit pushed to the configuration repository, checked, its outcome posted
/// on it as a commit status. Runs for every push, the platform's own included.
/// </summary>
public sealed class ConfigValidatePushJob(
    Config.ConfigPushValidator validator, Config.ConfigRepository repository, EnvironmentMigrator migrator, EnvironmentStore environments,
    TenancyDbContext db, Dcms.Shared.Security.Authorization.IPermissionResolver permissions, IAuditRecorder audit, PreviewEnvironments previews,
    ILogger<ConfigValidatePushJob> logger)
    : IJobHandler<ConfigValidatePushPayload>
{
    public const string Kind = EnvironmentJobKinds.ValidatePush;

    public async Task<object?> RunAsync(ConfigValidatePushPayload payload, IJobContext context)
    {
        // A solution's repository (ADR 0045): checked, and deployed along that solution's own
        // pipeline, its preview branches previewed (part 2).
        string? configRepo;
        Solution? solution;
        Guid? lane;
        using (Dcms.Shared.Data.Rls.RlsScope.Tenant(context.TenantId!.Value))
        {
            configRepo = await db.Tenants.AsNoTracking().Where(t => t.Id == context.TenantId!.Value.ToString())
                .Select(t => t.ConfigRepoFullName).FirstOrDefaultAsync(context.Cancellation);
            // ADR 0048: a lane's own repository holds that lane's environments, and deploys only among them.
            lane = await db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking()
                .Where(l => l.TenantId == context.TenantId!.Value && l.RepoFullName == payload.Repo).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(context.Cancellation);
            if (lane is not null) configRepo = payload.Repo;
            solution = configRepo == payload.Repo ? null : await db.Solutions.IgnoreTenantFilter().AsNoTracking()
                .FirstOrDefaultAsync(s => s.TenantId == context.TenantId!.Value && s.RepoFullName == payload.Repo, context.Cancellation);
        }
        if (configRepo != payload.Repo)
        {
            if (payload.Sha.Trim('0').Length == 0)
            {
                return new
                {
                    deleted = payload.Branch,
                    previewRemoved = solution is not null && await previews.RemoveAsync(context.TenantId!.Value, payload.Branch, context.Cancellation, solution),
                };
            }
            var checkedOnly = await validator.ValidateAsync(payload.Repo, payload.Sha, context.Cancellation);
            var deployed = checkedOnly.Count == 0 && solution is not null ? await AutoDeployAsync(payload, context, solution) : [];
            return new { valid = checkedOnly.Count == 0, problems = checkedOnly, deployed };
        }
        // A deleted branch: its preview environment goes with it.
        if (payload.Sha.Trim('0').Length == 0)
        {
            return new { deleted = payload.Branch, previewRemoved = await previews.RemoveAsync(context.TenantId!.Value, payload.Branch, context.Cancellation) };
        }
        var problems = await validator.ValidateAsync(payload.Repo, payload.Sha, context.Cancellation);
        var outcomes = problems.Count == 0 ? await AutoDeployAsync(payload, context, lane: lane) : [];
        return new { valid = problems.Count == 0, problems, deployed = outcomes };
    }

    /// <summary>
    /// ADR 0044 GC4.4: every environment whose <see cref="TenantEnvironment.AutoDeployFrom"/> names what
    /// moved -- an environment (by name) it promotes from, or a branch it takes from -- deploys it.
    /// An environment's branch, which only the platform writes, deploys as its commit's author (who
    /// committed in the console). Any other branch opens a deploy request: a pusher's account is no
    /// DCMS identity (its email is its owner's to change), so someone who may deploy approves it. So
    /// too when the author may not deploy there, the environment wants approvals, or a conflict
    /// needs deciding.
    /// </summary>
    /// <param name="solution">ADR 0045: a solution's push, deployed among the environments it is installed in, along its pipeline there.</param>
    /// <param name="lane">ADR 0048: pushed to that lane's own repository (null: the workspace's single one, not yet split).</param>
    private async Task<List<string>> AutoDeployAsync(ConfigValidatePushPayload payload, IJobContext context, Solution? solution = null, Guid? lane = null)
    {
        var ct = context.Cancellation;
        var tenantId = context.TenantId!.Value;
        await previews.EnsureAsync(tenantId, payload.Branch, ct, solution, lane: lane);
        environments.Evict(tenantId);
        var all = (await environments.ListAsync(tenantId, ct)).Where(e => e.HeadCommit is not null && (lane is null || e.Lane == lane)).ToList();
        if (solution is not null)
        {
            var views = new List<TenantEnvironment>();
            foreach (var e in all) views.AddRange((await migrator.SolutionViewsAsync(e, ct)).Where(v => v.Solution!.Id == solution.Id && v.HeadCommit is not null));
            all = views;
        }
        var owner = all.FirstOrDefault(e => e.BranchName == payload.Branch);
        var moved = owner?.Name ?? payload.Branch;
        var outcomes = new List<string>();
        foreach (var target in all.Where(e => e.Id != owner?.Id && Config.BranchPatterns.Matches(e.AutoDeployFrom, moved)))
        {
            try
            {
                outcomes.Add($"{target.Name}: {await AutoDeployAsync(payload, target, owner, ct)}");
            }
            catch (EnvironmentMigrationException ex)
            {
                outcomes.Add($"{target.Name}: refused ({ex.Key} {ex.Detail})");
                logger.LogWarning("Auto-deploy of {Branch} into {Environment} refused: {Key} {Detail}", payload.Branch, target.Name, ex.Key, ex.Detail);
            }
        }
        return outcomes;
    }

    private async Task<string> AutoDeployAsync(ConfigValidatePushPayload payload, TenantEnvironment target, TenantEnvironment? owner, CancellationToken ct)
    {
        TenantEnvironment source;
        string? email;
        if (owner is not null)
        {
            if (!target.PromotesFrom.Contains(owner.Id) || owner.Lane != target.Lane) return "not a source";
            // The branch only the platform writes: its head is what was pushed, its author who committed.
            source = new TenantEnvironment
            {
                Id = owner.Id, TenantId = owner.TenantId, Name = owner.Name, Branch = owner.Branch, HeadCommit = payload.Sha,
                Purpose = owner.Purpose, MergesOwnChangesOnly = owner.MergesOwnChangesOnly, PromotesFrom = owner.PromotesFrom,
            };
            if (owner.Solution is { } held)
            {
                source = source.ForSolution(held, new SolutionEnvironment { Branch = owner.Branch, HeadCommit = payload.Sha, PromotesFrom = owner.PromotesFrom });
            }
            await using var git = repository.Open(payload.Repo);
            email = (await git.LogAsync(payload.Sha, ct, max: 1)).SingleOrDefault()?.AuthorEmail;
        }
        else
        {
            source = await migrator.BranchSourceAsync(target, payload.Branch, ct);
            if (source.HeadCommit != payload.Sha) return "moved since";
            email = null;
        }
        var pending = await migrator.PendingAsync(target, source, ct);
        if (pending.Count == 0) return "nothing pending";

        Guid? user = null;
        if (email is { Length: > 0 })
        {
            using (target.Scope())
            {
                var lowered = email.ToLowerInvariant();
#pragma warning disable CA1862 // SQL: a comparison with StringComparison has no translation
                user = await db.Memberships.AsNoTracking()
                    .Where(m => m.TenantId == target.TenantId && m.Email.ToLower() == lowered).Select(m => (Guid?)m.UserId).FirstOrDefaultAsync(ct);
#pragma warning restore CA1862
            }
        }
        var mayDeploy = false;
        if (user is not null)
        {
            using (target.Scope())
            {
                mayDeploy = (await permissions.GetPermissionsAsync(target.TenantId, user.Value, ct)).Contains(Dcms.Shared.Security.PlatformPermissions.EnvironmentsPromote);
            }
        }
        // A preview takes its branch whole, as the platform: it holds no data, and only who may push
        // configuration (environments:commit) can move the branch, every commit of it checked.
        if (owner is null && PreviewEnvironments.IsPreviewOf(target, payload.Branch))
        {
            var previewed = await EnvironmentLock.RunAsync(db, target.Id, ct, () =>
                migrator.ApplyAsync(target, source, pending[^1].Migration.MigrationId, new Dictionary<string, string>(), new EnvironmentApplier(null, true), ct));
            audit.Record(AuditActions.EnvironmentMigrationApplied).InTenant(target.TenantId).With("environment", target.Name)
                .For("environment_migration", pending[^1].Migration.MigrationId, null).With("source", payload.Branch)
                .With("migrations", previewed).With("automatic", true).With("preview", true);
            await audit.FlushAsync(ct);
            environments.Evict(target.TenantId);
            return $"previewed {previewed}";
        }
        var decide = pending.Any(p => p.Changes.Any(c => c.Outcome == ChangeOutcome.Conflict));
        if (!mayDeploy || target.RequiredApprovals > 0 || decide)
        {
            var request = await repository.OpenDeployRequestAsync(payload.Repo, source.BranchName, target.BranchName,
                $"Deploy {source.Name} into {target.Name}",
                string.Join("\n", pending.Select(p => $"- {p.Migration.Name} ({p.Migration.CommitSha?[..12]})"))
                + (decide ? "\n\nA conflict needs someone to decide it in the console." : ""), ct);
            return $"deploy request #{request?.Number}";
        }
        var upTo = pending[^1].Migration.MigrationId;
        var applied = await EnvironmentLock.RunAsync(db, target.Id, ct, () =>
            migrator.ApplyAsync(target, source, upTo, new Dictionary<string, string>(), new EnvironmentApplier(user, false), ct));
        audit.Record(AuditActions.EnvironmentMigrationApplied)
            .InTenant(target.TenantId)
            .With("environment", target.Name)
            .For("environment_migration", upTo, null)
            .With("source", source.Name)
            .With("migrations", applied)
            .With("automatic", true);
        await audit.FlushAsync(ct);
        environments.Evict(target.TenantId);
        return $"deployed {applied}";
    }
}

internal static class EnvironmentLock
{
    /// <summary>Runs <paramref name="work"/> holding every one of <paramref name="environmentIds"/>' locks, taken in order.</summary>
    public static Task<T> RunAllAsync<T>(TenancyDbContext db, Guid[] environmentIds, Func<Task<T>> work, CancellationToken ct) =>
        environmentIds.Length == 0
            ? work()
            : RunAsync(db, environmentIds[0], ct, () => RunAllAsync(db, environmentIds[1..], work, ct));

    /// <summary>
    /// Runs <paramref name="work"/> holding the environment's migration lock, a session advisory
    /// lock on a connection held open for the duration; a refusal becomes a job failure that is
    /// not retried, because the same input would be refused again.
    /// </summary>
    public static async Task<T> RunAsync<T>(TenancyDbContext db, Guid environmentId, CancellationToken ct, Func<Task<T>> work)
    {
        var key = $"environment-migrations:{environmentId:N}";
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // As long as the deployment ahead takes: the usual 30 seconds would fail this one instead.
            var limit = db.Database.GetCommandTimeout();
            db.Database.SetCommandTimeout(0);
            try
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock(hashtextextended({key}, 0))", ct);
            }
            finally
            {
                db.Database.SetCommandTimeout(limit);
            }
            try
            {
                return await work();
            }
            catch (EnvironmentMigrationException ex)
            {
                throw new JobFailedException(ex.Key, ex.Detail);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({key}, 0))", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}

internal static class EnvironmentJobContext
{
    /// <summary>The environment a job runs in (ADR 0028); a job refused when it has gone.</summary>
    public static async Task<TenantEnvironment> JobTargetAsync(this EnvironmentStore environments, IJobContext context)
    {
        var tenantId = context.TenantId!.Value;
        // A job runs on the worker, whose cached list may predate the change that queued it (a
        // new environment, a flag just set): the job works from what the database says now.
        environments.Evict(tenantId);
        return await environments.GetAsync(tenantId, context.EnvironmentId ?? tenantId, context.Cancellation)
               ?? throw new JobFailedException("environments.errors.environmentGone");
    }

    /// <summary>The job's environment and the one it takes configuration from, both of its tenant.</summary>
    public static async Task<(TenantEnvironment Target, TenantEnvironment Source)> JobPairAsync(
        this EnvironmentStore environments, IJobContext context, Guid sourceId)
    {
        var target = await environments.JobTargetAsync(context);
        var source = await environments.GetAsync(target.TenantId, sourceId, context.Cancellation)
                     ?? throw new JobFailedException("environments.errors.environmentGone");
        return (target, source);
    }
}
