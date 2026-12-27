using Microsoft.EntityFrameworkCore;

namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// A migration as applied in one environment (ADR 0026): a named, ordered set of configuration
/// changes, cut in <see cref="OriginEnvironmentId"/> and applied — in the same order and under the same
/// <see cref="MigrationId"/> — in every environment downstream. The environment it was cut in holds
/// a row too, so an environment's rows are its whole history, which is what the next environment
/// reads to learn what is pending.
///
/// <para>Each row carries the migration itself (name, changes), not a pointer: history, review and
/// rollback keep working after the environment it came from is deleted.</para>
/// </summary>
public sealed class EnvironmentMigration : EnvironmentEntity
{
    public Guid MigrationId { get; set; }
    /// <summary>The environment the migration was cut in (column <c>OriginTenantId</c>, from ADR 0026).</summary>
    public Guid OriginEnvironmentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? AuthorUserId { get; set; }
    public string? AuthorEmail { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The changes, in order: <c>[{kind, key, label, op, before, after}]</c>.</summary>
    public string ChangesJson { get; set; } = "[]";

    /// <summary>Order of application in this environment.</summary>
    public long Order { get; set; }
    public DateTimeOffset AppliedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? AppliedBy { get; set; }
    /// <summary>What the reviewer chose for each conflicting change: <c>{"kind/key": "overwrite"|"skip"}</c>.</summary>
    public string ResolutionsJson { get; set; } = "{}";
    public DateTimeOffset? RolledBackAt { get; set; }

    /// <summary>The solution this entry of the deployment log is about (ADR 0045); null for the workspace's own, main.</summary>
    public Guid? SolutionId { get; set; }

    /// <summary>The commit this is in the configuration repository (ADR 0044): the commit cut, or the one deployed. Null before git.</summary>
    public string? CommitSha { get; set; }
}

/// <summary>
/// An environment's configuration as of its last cut or apply: what "unpublished changes" are
/// measured against. One row per environment; <c>{kind: {key: value}}</c>.
/// </summary>
public sealed class EnvironmentBaseline : EnvironmentEntity
{
    public string ItemsJson { get; set; } = "{}";

    /// <summary>
    /// <c>{kind: {key: row id}}</c> for the items of a kind that can rename (ADR 0044): which row
    /// each baseline key was, so a key that changed reads as a rename, not a removal and an add.
    /// </summary>
    public string IdsJson { get; set; } = "{}";

    /// <summary>The commit these items are (ADR 0044): HEAD of the environment's branch. Null before git.</summary>
    public string? CommitSha { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The solution whose HEAD this is (ADR 0045); null for the workspace's own, main.</summary>
    public Guid? SolutionId { get; set; }
}

/// <summary>
/// Who owns a kind of configuration in an environment, or one item of it (ADR 0026): edited
/// here, written by migrations, or both. An item row overrides its kind's; no row is
/// <see cref="EnvironmentOwnership.Mixed"/>.
/// </summary>
public sealed class EnvironmentPolicy : EnvironmentEntity
{
    public string Kind { get; set; } = string.Empty;
    public string? ItemKey { get; set; }
    public EnvironmentOwnership Mode { get; set; }
}

public enum EnvironmentOwnership
{
    /// <summary>Edited here, and migrations apply to it too.</summary>
    Mixed,
    /// <summary>Edited here; migrations skip it.</summary>
    Local,
    /// <summary>Only migrations write it; they also delete what the source removed.</summary>
    Managed,
}

public static class EnvironmentPolicies
{
    /// <summary>The kinds whose policies decide <paramref name="kind"/>'s: a collection's order goes with its content.</summary>
    public static string[] KindsFor(string kind) => kind == "content-order" ? [kind, "content"] : [kind];

    /// <summary>The item's own policy, else its kind's, else <see cref="EnvironmentOwnership.Mixed"/>.</summary>
    public static EnvironmentOwnership Ownership(IEnumerable<EnvironmentPolicy> policies, string kind, string key)
    {
        var mine = policies.Where(p => KindsFor(kind).Contains(p.Kind)).ToList();
        return (mine.FirstOrDefault(p => p.Kind == kind && p.ItemKey == key)
                ?? mine.FirstOrDefault(p => p.Kind == kind && p.ItemKey == null)
                ?? mine.FirstOrDefault(p => p.ItemKey == null))?.Mode
               ?? EnvironmentOwnership.Mixed;
    }

    /// <summary>
    /// Whether <paramref name="kind"/>'s item <paramref name="key"/> is left to deployments in
    /// environment <paramref name="environmentId"/> — the question a write in that environment
    /// asks, as <c>EnvironmentOwnershipMiddleware</c> does for routes.
    /// </summary>
    public static async Task<bool> IsManagedAsync(TenancyDbContext db, Guid tenantId, Guid environmentId, string kind, string key, CancellationToken ct)
    {
        var kinds = KindsFor(kind);
        // rls: names the tenant and the environment; the caller is in its scope.
        var policies = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.EnvironmentPolicies)
                .Where(p => p.TenantId == tenantId && p.EnvironmentId == environmentId && kinds.Contains(p.Kind)), ct);
        return Ownership(policies, kind, key) == EnvironmentOwnership.Managed;
    }
}

/// <summary>
/// One environment using another's resource (ADR 0026), set up in the consuming environment
/// (<see cref="TenantEntity.TenantId"/>) and only ever within one workspace.
/// <list type="bullet">
/// <item><c>app</c>: the consumer's <c>/api/{TargetKey}</c> is served by the target's app of that
/// slug — its published content, its Dynamic Apps data — read only, or read and write.</item>
/// <item><c>users</c>: the consumer's sites sign people in through the target's realm — its users
/// and groups — while who may do what stays the consumer's own (its roles, grants and site rules,
/// which then name the target's people). One per consumer, and never a chain.</item>
/// </list>
/// </summary>
public sealed class EnvironmentLink : EnvironmentEntity
{
    /// <summary>The environment providing what is linked (column <c>TargetTenantId</c>, from ADR 0026).</summary>
    public Guid TargetEnvironmentId { get; set; }
    public string Kind { get; set; } = EnvironmentLinkKinds.App;
    public string? TargetKey { get; set; }
    public EnvironmentLinkAccess Access { get; set; } = EnvironmentLinkAccess.Read;

    /// <summary>
    /// What a <c>contracts</c> link may call (<c>{contractId}/{Operation}</c>) or a <c>tables</c>
    /// link may do (<c>{table}:{read|create|update|delete}</c>); anything else is refused.
    /// </summary>
    public List<string> Grants { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class EnvironmentLinkKinds
{
    public const string App = "app";
    public const string Users = "users";

    /// <summary>A plugin here calls contract operations of an instance there, run as that environment (ADR 0028).</summary>
    public const string Contracts = "contracts";

    /// <summary>Dynamic Apps tables of an instance there, by table and verb: data access, not part of the model.</summary>
    public const string Tables = "tables";

    /// <summary>The cached links of one consuming environment: read by content-api, cleared by admin-api on any change.</summary>
    public static string CacheKey(Guid environmentId) => $"t:{environmentId}:environment-links:v3";
}

/// <summary>
/// Whose realm signs people in for an environment's sites: a <c>users</c> link's target, or its
/// own. One realm per environment, keyed by the environment's id (ADR 0028), so production's is
/// keyed by the tenant's, as it always was.
/// </summary>
public static class EnvironmentRealm
{
    /// <summary>The realm of the tenant's environment in force (<see cref="Rls.RlsScope.EnvironmentFor"/>), production's otherwise.</summary>
    public static async Task<Guid> OfAsync(TenancyDbContext db, Guid tenantId, CancellationToken ct)
    {
        var environmentId = Rls.RlsScope.EnvironmentFor(tenantId) ?? tenantId;
        using var rls = Rls.RlsScope.Environment(tenantId, environmentId);
        return await db.EnvironmentLinks.IgnoreTenantFilter().AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.EnvironmentId == environmentId && l.Kind == EnvironmentLinkKinds.Users)
            .Select(l => (Guid?)l.TargetEnvironmentId).FirstOrDefaultAsync(ct) ?? environmentId;
    }

    /// <summary>The environments of the tenant whose sites sign people in through <paramref name="realmId"/>'s realm.</summary>
    public static async Task<List<Guid>> ConsumersAsync(TenancyDbContext db, Guid tenantId, Guid realmId, CancellationToken ct)
    {
        // rls: platform -- the links are rows of the consumers, which are what is being looked
        // for; the tenant is named.
        using var rls = Rls.RlsScope.Platform();
        return await db.EnvironmentLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.TargetEnvironmentId == realmId && l.Kind == EnvironmentLinkKinds.Users)
            .Select(l => l.EnvironmentId).ToListAsync(ct);
    }

    /// <summary>The tenant an environment belongs to; null for one that does not exist.</summary>
    public static async Task<Guid?> TenantOfAsync(TenancyDbContext db, Guid environmentId, CancellationToken ct)
    {
        // rls: platform -- one environment row, by its globally unique id, to learn its tenant.
        using var rls = Rls.RlsScope.Platform();
        return await db.Environments.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.Id == environmentId).Select(e => (Guid?)e.TenantId).FirstOrDefaultAsync(ct);
    }
}

/// <summary>A link as content-api caches it.</summary>
public sealed record EnvironmentLinkEntry(string Kind, string? TargetKey, Guid TargetEnvironmentId, EnvironmentLinkAccess Access, List<string>? Grants = null);

public enum EnvironmentLinkAccess
{
    Read,
    ReadWrite,
}

/// <summary>
/// A value that differs between environments (ADR 0044): configuration names it as
/// <c>${{ vars.NAME }}</c> or <c>${{ secrets.NAME }}</c>, and each environment holds its own, so
/// the same configuration deploys everywhere. A secret is Transit-encrypted and never read back.
/// </summary>
public sealed class EnvironmentVariable : EnvironmentEntity
{
    public string Name { get; set; } = string.Empty;
    /// <summary>The value of a plain variable; null for a secret.</summary>
    public string? Value { get; set; }
    /// <summary>A secret's value, Transit-encrypted (<c>dcms-environment-secrets</c>); null for a plain variable.</summary>
    public string? Ciphertext { get; set; }
    public bool IsSecret { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? UpdatedBy { get; set; }
}

/// <summary>
/// Where an item's live value came from a variable (ADR 0044): the item holds the resolved value,
/// which the runtime reads; this keeps the expression, so the item is exported with it again
/// while the two still agree. <see cref="Path"/> is a JSON pointer into the item's value, or
/// <c>$secrets/{name}</c> for a secret the item's kind keeps in its own store.
/// </summary>
public sealed class ConfigBinding : EnvironmentEntity
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Expression { get; set; } = string.Empty;
}
