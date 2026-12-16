namespace Dcms.AdminApi.Media
{
    /// <summary>One file of a Google Drive import: what admin-api's endpoint enqueues and jobs-worker's handler runs.</summary>
    public static class DriveFileJobContract
    {
        public const string Kind = "media.drive-file";

        /// <summary>The Data Protection purpose the token is sealed under: one key ring, admin-api seals, jobs-worker opens.</summary>
        public const string TokenPurpose = "Dcms.Jobs.DriveImport.Token.v1";
    }

    /// <param name="ProtectedToken">The picker's access token, encrypted with <see cref="DriveFileJobContract.TokenPurpose"/>.</param>
    public sealed record DriveFilePayload(string FileId, string Name, Guid? FolderId, string ProtectedToken, Guid? UploadedBy);
}

namespace Dcms.AdminApi.Environments
{
    /// <summary>The environment jobs (ADR 0026): enqueued by admin-api's endpoints, run by jobs-worker.</summary>
    public static class EnvironmentJobKinds
    {
        public const string Copy = "environments.copy";
        public const string Apply = "environments.apply";
        public const string Rollback = "environments.rollback";
        public const string GitConvert = "environments.git-convert";
        public const string UnifyCode = "code.unify-repos";
        public const string ValidatePush = "config.validate-push";
    }

    /// <summary>ADR 0044 GC4.1: checks one commit pushed to the configuration repository.</summary>
    public sealed record ConfigValidatePushPayload(string Repo, string Sha, string Branch);

    /// <summary>Moves the workspace's configuration into its configuration repository (ADR 0044 GC1.3).</summary>
    /// <param name="Solutions">ADR 0045 S6: catalogue solutions (name, version) installed in production once it is in git.</param>
    public sealed record EnvironmentGitConvertPayload(Guid? By, List<CatalogPick>? Solutions = null);

    public sealed record CatalogPick(string Name, string Version);

    /// <summary>ADR 0044 GC3.5: one repository per site and Functions app, shared by every environment.</summary>
    public sealed record CodeUnifyPayload(Guid? By);

    /// <param name="Branch">ADR 0044 GC4.3: a configuration branch it comes from instead of <paramref name="Source"/>.</param>
    /// <param name="Solution">ADR 0045: the solution deployed, along its own pipeline; null for main.</param>
    /// <param name="Package">ADR 0045 S4: a package's import or uninstall, whose branch the platform made; set by the server only.</param>
    /// <param name="Version">ADR 0045 part 2: a version of the solution (its tag) it comes from instead.</param>
    public sealed record EnvironmentApplyPayload(Guid Source, Guid UpTo, Dictionary<string, string> Resolutions, Guid? AppliedBy, bool IsSuperAdmin = false,
        string? Branch = null, Guid? Solution = null, PackageStep? Package = null, string? Version = null);

    /// <param name="Version">The version imported; null: an uninstall.</param>
    /// <param name="Managed">Its items locked to deployments where it lands.</param>
    public sealed record PackageStep(string? Version, bool Managed);

    public sealed record EnvironmentRollbackPayload(Guid MigrationId, Dictionary<string, string> Resolutions, Guid? By = null, bool IsSuperAdmin = false,
        Guid? Solution = null);

    /// <param name="Data">The data scopes to copy as well (<see cref="Dcms.PluginSdk.Abstractions.IEnvironmentDataCopier.Scope"/>); configuration always comes.</param>
    /// <param name="Empty">Part 2: copy nothing; in a workspace in git, give the environment a branch of its own.</param>
    public sealed record EnvironmentCopyPayload(Guid Source, List<string>? Data = null, bool Empty = false);

    /// <summary>
    /// ADR 0045 part 2: every write to a configuration or solution repository runs as one of these
    /// jobs in jobs-worker, under the environment's lock; the routes only check and enqueue.
    /// </summary>
    public static class SolutionJobKinds
    {
        public const string Commit = "environments.commit";
        public const string Withdraw = "environments.withdraw";
        public const string Create = "solutions.create";
        public const string Install = "solutions.install";
        public const string Move = "solutions.move";
        public const string Version = "solutions.version";
        public const string Import = "solutions.import";
        public const string Uninstall = "solutions.uninstall";
        public const string Delete = "solutions.delete";
        public const string CatalogPublish = "solutions.catalog-publish";
        public const string StartChange = "solutions.start-change";
        public const string ExportEnvironment = "solutions.export-environment";
        public const string Sweep = "solutions.sweep";
    }

    /// <summary>Commits the environment's changes (all, or <paramref name="Changes"/>) onto its branch of <paramref name="Solution"/> (null: main).</summary>
    public sealed record EnvironmentCommitPayload(string Name, string? Description, List<string>? Changes, Guid? By, string? Email, Guid? Solution);

    public sealed record EnvironmentWithdrawPayload(Guid MigrationId, Guid? Solution);

    /// <param name="Id">Chosen by the route, which answers with it: the solution's id from the start.</param>
    public sealed record SolutionCreatePayload(Guid Id, string UniqueName, string DisplayName, string? Description, Guid? PublisherId);

    public sealed record SolutionInstallPayload(Guid Solution);

    /// <summary>Items (<c>kind/key</c>) of the job's environment moved into <paramref name="Solution"/>.</summary>
    public sealed record SolutionMovePayload(Guid Solution, List<string> Items, string? By);

    /// <summary>Tags the head of <paramref name="Solution"/> in the job's environment <c>v{Version}</c> and packages it.</summary>
    public sealed record SolutionVersionPayload(Guid Solution, string Version, string? Notes, Guid? By);

    /// <summary>
    /// ADR 0048: the job's environment exported as a new solution: made there, <paramref name="Items"/>
    /// (null: everything the environment holds itself) moved into it, committed, and versioned.
    /// </summary>
    public sealed record SolutionExportEnvironmentPayload(
        Guid Id, string UniqueName, string DisplayName, Guid? PublisherId, List<string>? Items, string Version, string? Notes, Guid? By, string? Email);

    /// <summary>Where a package comes from: an upload (<c>POST /api/admin/solutions/uploads</c>) or the platform catalogue.</summary>
    public sealed record PackageSource(Guid? UploadId = null, string? CatalogName = null, string? CatalogVersion = null);

    /// <summary>Imports a package into the job's environment, then deploys it there, as every deployment is.</summary>
    public sealed record SolutionImportPayload(PackageSource Source, SolutionPackages.ImportChoices Choices, Guid? By, bool IsSuperAdmin);

    public sealed record SolutionUninstallPayload(Guid Solution, bool ConfirmRemovals, Guid? By, bool IsSuperAdmin);

    /// <summary>A solution installed nowhere: its row and versions go, its repository is archived (kept, read-only).</summary>
    public sealed record SolutionDeletePayload(Guid Solution);

    /// <summary>
    /// Part 2: a new branch of the solution's repository at what the job's environment holds, and,
    /// when <paramref name="Preview"/>, a preview environment forked from that environment that follows it.
    /// </summary>
    public sealed record SolutionStartChangePayload(Guid Solution, string Branch, bool Preview);

    /// <summary>A workspace's kept version of a solution, published to the platform catalogue (a platform job, part 2).</summary>
    public sealed record SolutionCatalogPublishPayload(Guid TenantId, Guid Solution, string Version);
}

namespace Dcms.AdminApi.Sites.Audits
{
    /// <summary>A site audit (#649): enqueued by admin-api's endpoint, run by jobs-worker.</summary>
    public static class SiteAuditJobContract
    {
        public const string Kind = "site.audit";
    }

    public sealed record SiteAuditPayload(Guid AuditId);
}
