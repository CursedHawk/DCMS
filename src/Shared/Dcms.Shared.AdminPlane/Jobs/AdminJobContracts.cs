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
    public sealed record EnvironmentApplyPayload(Guid Source, Guid UpTo, Dictionary<string, string> Resolutions, Guid? AppliedBy, bool IsSuperAdmin = false,
        string? Branch = null, Guid? Solution = null, PackageStep? Package = null);

    /// <param name="Version">The version imported; null: an uninstall.</param>
    /// <param name="Managed">Its items locked to deployments where it lands.</param>
    public sealed record PackageStep(string? Version, bool Managed);

    public sealed record EnvironmentRollbackPayload(Guid MigrationId, Dictionary<string, string> Resolutions, Guid? By = null, bool IsSuperAdmin = false,
        Guid? Solution = null);

    /// <param name="Data">The data scopes to copy as well (<see cref="Dcms.PluginSdk.Abstractions.IEnvironmentDataCopier.Scope"/>); configuration always comes.</param>
    public sealed record EnvironmentCopyPayload(Guid Source, List<string>? Data = null);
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
