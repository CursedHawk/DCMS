using Finbuckle.MultiTenant.Abstractions;

namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// A tenant organisation. Doubles as the Finbuckle <see cref="ITenantInfo"/>
/// payload: <see cref="Id"/> is the uuid (as string), <see cref="Identifier"/>
/// is the slug. The tenants table is not itself tenant-scoped.
/// </summary>
public sealed class Tenant : ITenantInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Identifier { get; set; } = string.Empty;
    public string? Name { get; set; }
    public TenantStatus Status { get; set; } = TenantStatus.Active;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// How much the tenant's media library may hold, originals and renditions together — the
    /// same total the console's tenant list shows. New uploads are refused once it is reached.
    /// Set per tenant from the platform console.
    /// </summary>
    public long StorageQuotaBytes { get; set; } = DefaultStorageQuotaBytes;

    public const long DefaultStorageQuotaBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// The platform console's overrides of <see cref="TenantLimits"/> (ADR 0042), as a JSON object
    /// of limit key to number; null, or a key absent, is the platform default.
    /// </summary>
    public string? LimitsJson { get; set; }

    /// <summary>
    /// Set when the workspace was deleted (ADR 0043): it is suspended from then, can be restored,
    /// and jobs-worker's <c>tenants.purge</c> destroys it once the platform's grace period has passed.
    /// </summary>
    public DateTimeOffset? DeletionScheduledAt { get; set; }

    /// <summary>The workspace's feature overrides (ADR 0043) as jsonb, <c>{ "key": value }</c>; absent keys are the platform's defaults.</summary>
    public string? FeaturesJson { get; set; }

    /// <summary>
    /// The workspace's configuration repository in Forgejo (ADR 0044): since ADR 0048 its main lane's
    /// (<c>org/default</c> while it runs production alone, then the lane's name), kept in step with
    /// that lane's <see cref="EnvironmentLane.RepoFullName"/>; null until made.
    /// </summary>
    public string? ConfigRepoFullName { get; set; }

    /// <summary>Forgejo's id for it, which a rename does not change.</summary>
    public long? ConfigRepoId { get; set; }

    /// <summary>
    /// When the workspace moved to git-held configuration (ADR 0044). Null: deployments still work
    /// from migrations and baselines in the database, as before.
    /// </summary>
    public DateTimeOffset? GitConfigAt { get; set; }

    /// <summary>When each site and functions app's per-environment repositories became one, shared by every environment (ADR 0044 GC3.5).</summary>
    public DateTimeOffset? CodeReposUnifiedAt { get; set; }

    /// <summary>When each lane got a repository of its own and the main lane's took its name (ADR 0048).</summary>
    public DateTimeOffset? LaneReposAt { get; set; }

    /// <summary>
    /// ADR 0044 GC4.5: configuration branches (globs, comma-separated) that each get a preview
    /// environment of their own when pushed, following them push by push, gone with the branch.
    /// </summary>
    public string? PreviewBranches { get; set; }

    /// <summary>
    /// ADR 0044 GC5.1: which published content goes into git with the configuration, as
    /// comma-separated globs of <c>{app}/{type}</c> (e.g. <c>blog/post, docs/*</c>); none when null.
    /// Content outside stays each environment's, moved by choosing it per deployment as before git.
    /// </summary>
    public string? ContentInGit { get; set; }

    public Guid TenantId => Guid.Parse(Id);
}

public enum TenantStatus
{
    Active,
    Suspended,
}
