namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// A lane of a workspace's environments (ADR 0046): the stages one thing moves through on its way
/// live. The main lane holds the workspace's own pipeline and ends in production; each service has a
/// lane of its own (hr-dev → hr-live). Feature and preview environments belong to the lane of the
/// stage they branched from. A lane's last stage (highest <see cref="TenantEnvironment.Order"/>) is
/// its live stage; that is derived, not stored.
/// </summary>
public sealed class EnvironmentLane : TenantEntity
{
    /// <summary>The main lane's id is the tenant id, as production's is.</summary>
    public bool IsMain => Id == TenantId;

    /// <summary>For people: unique within the workspace.</summary>
    public string Name { get; set; } = "Main";

    /// <summary>A colour token the console maps to its palette (harbor, lagoon, …); unknown ones fall back.</summary>
    public string Color { get; set; } = "harbor";

    /// <summary>Position among the workspace's lanes, the main lane first.</summary>
    public int Order { get; set; }

    /// <summary>
    /// The lane's own configuration repository (ADR 0048): <c>org/{repo}</c>, its environments one
    /// branch each. Null until made; until then the lane's branches are in the workspace's
    /// (<see cref="Tenant.ConfigRepoFullName"/>), as before lanes had repositories.
    /// </summary>
    public string? RepoFullName { get; set; }

    /// <summary>Forgejo's id for it, which a rename does not change.</summary>
    public long? RepoId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The colours a lane may have, in the order new lanes take them.</summary>
    public static readonly string[] Colors = ["harbor", "lagoon", "ochre", "heath", "fern", "slate"];
}

/// <summary>How environments sit in lanes (ADR 0046): which stage of one lane pairs with which of another.</summary>
public static class EnvironmentLanes
{
    /// <summary>The lane's stages, front first (live last).</summary>
    public static List<TenantEnvironment> StagesOf(IEnumerable<TenantEnvironment> all, Guid lane) =>
        [.. all.Where(e => e.Lane == lane && e.Purpose != EnvironmentPurpose.Feature).OrderBy(e => e.Order).ThenBy(e => e.Name, StringComparer.Ordinal)];

    /// <summary>The stage an environment stands for: itself, or for a feature or preview the stage it branched from.</summary>
    public static TenantEnvironment StageOf(IReadOnlyList<TenantEnvironment> all, TenantEnvironment environment)
    {
        var seen = new HashSet<Guid>();
        var at = environment;
        while (at.Purpose == EnvironmentPurpose.Feature && at.ForkedFrom is { } parent && seen.Add(at.Id)
               && all.FirstOrDefault(e => e.Id == parent) is { } source)
        {
            at = source;
        }
        return at;
    }

    /// <summary>
    /// The stage of <paramref name="targetLane"/> that pairs with <paramref name="consumer"/>: as far from
    /// that lane's live stage as the consumer's stage is from its own, clamped to the lane's first stage.
    /// Production pairs with a service's live stage; staging and development with the stages before it.
    /// Null when the lane has no stages.
    /// </summary>
    public static TenantEnvironment? Paired(IReadOnlyList<TenantEnvironment> all, TenantEnvironment consumer, Guid targetLane)
    {
        var stage = StageOf(all, consumer);
        var own = StagesOf(all, stage.Lane);
        var fromLive = Math.Max(0, own.Count - 1 - own.FindIndex(e => e.Id == stage.Id));
        var target = StagesOf(all, targetLane);
        return target.Count == 0 ? null : target[Math.Max(0, target.Count - 1 - fromLive)];
    }

    /// <summary>The first of <paramref name="sources"/> outside <paramref name="target"/>'s lane, if any: deployments stay within a lane.</summary>
    public static TenantEnvironment? OutsideLane(IReadOnlyList<TenantEnvironment> all, TenantEnvironment target, IEnumerable<Guid> sources) =>
        sources.Select(s => all.FirstOrDefault(e => e.Id == s)).FirstOrDefault(e => e is not null && e.Lane != target.Lane);

    public const string CrossLaneRefusal = "An environment is deployed into only from its own lane.";

    /// <summary>The live stage of a lane: its last.</summary>
    public static TenantEnvironment? LiveOf(IEnumerable<TenantEnvironment> all, Guid lane) => StagesOf(all, lane).LastOrDefault();
}
