namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// Who makes solutions (ADR 0045), as Power Platform's publisher: its prefix starts the keys of the
/// items it adds, so two publishers' solutions never claim the same address. Its id travels in
/// packages, so the same publisher is recognised in another workspace.
/// </summary>
public sealed class Publisher : TenantEntity
{
    /// <summary>Unique within the workspace: lowercase letters, digits, dashes.</summary>
    public string UniqueName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>What new keys start with (<c>{prefix}-</c>); empty for none.</summary>
    public string Prefix { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A named, versioned set of configuration items with its own git repository (ADR 0045). Every
/// workspace has its <see cref="IsMain"/> solution, whose id is the tenant's: the configuration
/// repository of ADR 0044, holding every item no other solution owns. Its branch, head and
/// pipeline are the environments' own columns, and its baselines and log rows have no solution id.
/// </summary>
public sealed class Solution : TenantEntity
{
    public const string MainName = "main";

    /// <summary>Unique within the workspace; the repository's name.</summary>
    public string UniqueName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? PublisherId { get; set; }
    public string? RepoFullName { get; set; }
    public long? RepoId { get; set; }
    /// <summary>Arrived as a package rather than made here.</summary>
    public bool Imported { get; set; }

    /// <summary>The id the solution has where it was made, for one imported as a package: its upgrades are packages of that id.</summary>
    public Guid? OriginId { get; set; }

    /// <summary>The id its packages carry, the same in every workspace.</summary>
    public Guid PackageId => OriginId ?? Id;

    /// <summary>
    /// ADR 0045 part 2: what its variables mean, for whoever imports it -- <c>{"NAME": {"description", "default"}}</c>.
    /// Which variables it has comes from its items; this only explains them. Carried in its manifest.
    /// </summary>
    public string? VariablesJson { get; set; }

    /// <summary>
    /// ADR 0045 part 2: branch patterns of this solution's repository whose pushes get a preview
    /// environment of their own (as <see cref="Tenant.PreviewBranches"/> does for main).
    /// </summary>
    public string? PreviewBranches { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool IsMain => Id == TenantId;

    /// <summary>The workspace's main solution, as it is without a row: the configuration repository.</summary>
    public static Solution Main(Guid tenantId, string? configRepo) => new()
    {
        Id = tenantId, TenantId = tenantId, UniqueName = MainName, DisplayName = "Main", RepoFullName = configRepo,
    };
}

/// <summary>
/// The git state and pipeline every deployment reads (ADR 0044/0045): an environment's own for its
/// main solution, a <see cref="SolutionEnvironment"/> for any other.
/// </summary>
public interface IConfigBranchState
{
    string? Branch { get; set; }
    string? HeadCommit { get; set; }
    string? ForkCommit { get; set; }
    List<Guid> PromotesFrom { get; set; }
    int RequiredApprovals { get; set; }
    string? BranchSources { get; set; }
    string? AutoDeployFrom { get; set; }
}

/// <summary>A solution installed in an environment (ADR 0045): its branch there, head, pipeline and version.</summary>
public sealed class SolutionEnvironment : EnvironmentEntity, IConfigBranchState
{
    public Guid SolutionId { get; set; }
    public string? Branch { get; set; }
    public string? HeadCommit { get; set; }
    public string? ForkCommit { get; set; }
    /// <summary>The environments this solution deploys into this one from.</summary>
    public List<Guid> PromotesFrom { get; set; } = [];
    public int RequiredApprovals { get; set; }
    public string? BranchSources { get; set; }
    public string? AutoDeployFrom { get; set; }
    /// <summary>The version installed here, for a solution that arrived as a package.</summary>
    public string? Version { get; set; }
    /// <summary>Changed here only by deployments and upgrades: its items are locked.</summary>
    public bool Managed { get; set; }
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// An item a solution other than main owns in an environment (ADR 0045): exactly one owner per
/// item; an item without a row is main's.
/// </summary>
public sealed class SolutionComponent : EnvironmentEntity
{
    public Guid SolutionId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    /// <summary>The item's row where its kind renames (<c>LocalId</c>): a renamed item stays its solution's.</summary>
    public Guid? ItemId { get; set; }
}

/// <summary>
/// A version of a solution (ADR 0045 part 2): a commit tagged <c>v{Version}</c> in its repository
/// and, once packaged, the package file in the solutions bucket. The workspace's, like the solution.
/// </summary>
public sealed class SolutionVersion : TenantEntity
{
    public const string Made = "made";
    public const string Imported = "imported";
    public const string Catalogue = "catalogue";

    public Guid SolutionId { get; set; }
    public string Version { get; set; } = string.Empty;
    public string CommitSha { get; set; } = string.Empty;
    public string? Notes { get; set; }

    /// <summary><see cref="Made"/> here, <see cref="Imported"/> from a file, or installed from the <see cref="Catalogue"/>.</summary>
    public string Source { get; set; } = Made;

    /// <summary>The environment whose head it was made from (made versions).</summary>
    public Guid? MadeIn { get; set; }

    /// <summary>The package's object key; null when the file is gone (only the tag is left).</summary>
    public string? PackageKey { get; set; }
    public long? Size { get; set; }
    public string? Sha256 { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
