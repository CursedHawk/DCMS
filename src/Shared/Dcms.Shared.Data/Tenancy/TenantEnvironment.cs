namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// One environment of a tenant (ADR 0028): a stage of its pipeline, a feature branched from one,
/// or a service the others use. What it scopes carries its <see cref="TenantEntity.Id"/> as
/// <see cref="EnvironmentEntity.EnvironmentId"/>; what the workspace shares does not.
///
/// <para>Every tenant has its production environment, whose id is the tenant id, so every row
/// written before environments existed is production's already.</para>
/// </summary>
public sealed class TenantEnvironment : TenantEntity, IConfigBranchState
{
    public const string Production = "production";

    /// <summary>Unique within the tenant; what <c>X-Dcms-Environment</c> names.</summary>
    public string Name { get; set; } = Production;

    /// <summary>Position in its lane, lowest first: the lane's live stage has the highest (ADR 0046).</summary>
    public int Order { get; set; }

    /// <summary>The lane it is a stage of (ADR 0046); null: the main lane, whose id is the tenant id.</summary>
    public Guid? LaneId { get; set; }

    /// <summary>Its lane's id: <see cref="LaneId"/>, or the main lane's.</summary>
    public Guid Lane => LaneId ?? TenantId;

    public EnvironmentPurpose Purpose { get; set; } = EnvironmentPurpose.Stage;

    /// <summary>The environments allowed to deploy into this one.</summary>
    public List<Guid> PromotesFrom { get; set; } = [];

    /// <summary>What a feature environment was branched from.</summary>
    public Guid? ForkedFrom { get; set; }

    /// <summary>Deploying from here offers only the migrations cut here, not those inherited.</summary>
    public bool MergesOwnChangesOnly { get; set; }

    /// <summary>A feature environment deleted once everything it cut is deployed.</summary>
    public bool DeleteWhenMerged { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// When it could first be worked in; null while the copy it starts as is still being made, when
    /// nothing may open it -- what someone changed there meanwhile, the copy would write over.
    /// </summary>
    public DateTimeOffset? ReadyAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The copy's steps as it makes them (<c>EnvironmentSetup</c>), for whoever waits on it.</summary>
    public string? SetupJson { get; set; }

    public bool IsReady => ReadyAt is not null;

    /// <summary>The configuration repository's branch this environment follows (ADR 0044); its name when unset.</summary>
    public string? Branch { get; set; }

    /// <summary>The commit its configuration was last committed or deployed as: its branch's head, as this environment knows it.</summary>
    public string? HeadCommit { get; set; }

    /// <summary>A feature environment's starting commit: what "its own changes" are measured from.</summary>
    public string? ForkCommit { get; set; }

    /// <summary>The branch of each code repository this environment builds (ADR 0044): <c>release</c> in production.</summary>
    public string? CodeBranch { get; set; }

    /// <summary>
    /// ADR 0044 GC4.3: the configuration repository's branches (globs, comma-separated, e.g.
    /// <c>feature/*</c>) that this environment may take deployments from, besides the environments it
    /// promotes from. Null: none. Every commit such a branch brings must have passed its check.
    /// </summary>
    public string? BranchSources { get; set; }

    /// <summary>
    /// ADR 0044 GC4.4: what deploys here by itself when it moves (globs, comma-separated): another
    /// environment's name or a branch this environment takes from. Run as who moved it; when they may
    /// not deploy here, a deploy request is opened instead.
    /// </summary>
    public string? AutoDeployFrom { get; set; }

    /// <summary>ADR 0044 GC4.3: approvals a deploy request into this environment needs before it deploys. 0: none.</summary>
    public int RequiredApprovals { get; set; }

    /// <summary>ADR 0045: the solution new items made here belong to; null for main.</summary>
    public Guid? PreferredSolutionId { get; set; }

    /// <summary>
    /// ADR 0045: link references, <c>{name: environment id}</c> as JSON. A link's configuration
    /// names a reference, not an environment, so the same link points at each stage's own: a
    /// name bound here is that environment; one not bound is the environment of that name.
    /// </summary>
    public string? LinkReferencesJson { get; set; }

    /// <summary>The bound link references (<see cref="LinkReferencesJson"/>).</summary>
    public Dictionary<string, Guid> LinkReferences() =>
        LinkReferencesJson is { Length: > 0 } json
            ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Guid>>(json) ?? []
            : [];

    public string BranchName => Branch ?? Name;

    public bool IsProduction => Id == TenantId;

    /// <summary>Act as this environment until disposed (<see cref="Rls.RlsScope.Environment"/>).</summary>
    public IDisposable Scope() => Rls.RlsScope.Environment(TenantId, Id);

    /// <summary>
    /// The solution this object is a view of (ADR 0045), not mapped: null for the environment itself,
    /// which is its <see cref="Solution.Main"/> solution. A view carries the solution's branch, head,
    /// fork and pipeline in this environment in place of the environment's own.
    /// </summary>
    public Solution? Solution { get; private set; }

    /// <summary>This environment as it holds <paramref name="solution"/> at <paramref name="state"/>.</summary>
    public TenantEnvironment ForSolution(Solution solution, SolutionEnvironment state)
    {
        var view = (TenantEnvironment)MemberwiseClone();
        view.Solution = solution;
        (view.Branch, view.HeadCommit, view.ForkCommit) = (state.Branch, state.HeadCommit, state.ForkCommit);
        // Never fewer approvals than the environment's own pipeline wants: a solution's deployment can
        // take over what main holds here, and must not be the easier way in.
        (view.PromotesFrom, view.RequiredApprovals, view.BranchSources, view.AutoDeployFrom) =
            ([.. state.PromotesFrom], Math.Max(state.RequiredApprovals, RequiredApprovals), state.BranchSources, state.AutoDeployFrom);
        return view;
    }
}

public enum EnvironmentPurpose
{
    /// <summary>A stage of the pipeline: development, test, staging, production.</summary>
    Stage,
    /// <summary>Branched from another environment to build one feature, and merged back.</summary>
    Feature,
    /// <summary>
    /// Legacy (before ADR 0046): a service outside the pipeline. Converted at deploy into a stage of a
    /// lane of its own and never written again; kept so a row an older instance writes still loads.
    /// </summary>
    Service,
}
