using System.Text.Json;

namespace Dcms.PluginSdk.Abstractions;

/// <summary>
/// One kind of configuration a workspace's environments move between them as migrations
/// (ADR 0026): sites, plugin instances, roles — and whatever a plugin adds, the way Dynamic Apps
/// adds its applications. Content and data are never configuration.
///
/// <para>Registered (scoped) in <see cref="IPlugin.ConfigureServices"/> on the admin plane, or by
/// the host for its own kinds. The engine calls it inside the named tenant's database scope; an
/// implementation still names the tenant explicitly in every query, because it reads and writes
/// tenants other than the request's.</para>
///
/// <para>An item is addressed by a natural key that is the same in every environment — a slug,
/// never a row id, since each environment's rows have their own. Its value is everything that
/// moves, and nothing that does not: no ids, no timestamps, no secrets, no per-environment
/// addresses. Two environments holding the same configuration must export equal values, because
/// equality is how the engine tells a change from no change and a conflict from none.</para>
/// </summary>
public interface IEnvironmentConfigKind
{
    /// <summary>Stable id, e.g. <c>roles</c>, <c>plugins</c>, <c>dynamic-apps</c>.</summary>
    string Kind { get; }

    /// <summary>
    /// The permission whoever applies a change of this kind must hold in the receiving environment
    /// — the one its own screens require. A deployment is not a way round them.
    /// </summary>
    string? Permission => null;

    /// <summary>
    /// The instance (its slug) of the kind's plugin that an item configures, when
    /// <see cref="Permission"/> is a plugin key: plugin permissions are held per instance. Null,
    /// the default: the permission held on any instance does.
    /// </summary>
    string? InstanceOf(string key) => null;

    /// <summary>
    /// Where a migration applies this kind among the others, lowest first. The host's own kinds
    /// sit below 100 — roles, then plugin instances — so a plugin's kind (100 by default) finds
    /// the instance it configures already there.
    /// </summary>
    int Order => 100;

    /// <summary>
    /// The other items <paramref name="value"/> points at, by kind and key (ADR 0045): what a commit
    /// must also hold for it to apply, and what a solution brings along. A reference that is not
    /// <see cref="ConfigReference.Optional"/> must be there; an optional one (a role's grant on an
    /// instance) is merely reported. The instance <see cref="InstanceOf"/> names is a reference the
    /// engine adds itself, so a kind lists only the others. None, the default.
    /// </summary>
    IEnumerable<ConfigReference> References(string key, JsonElement value) => [];

    /// <summary>
    /// What is wrong with <paramref name="value"/> as this kind would refuse it when applied, said
    /// before any deployment (ADR 0045 part 2): a push to a configuration repository is checked
    /// with it, so a commit that cannot apply is never green. Only rules that need nothing but the
    /// value; none, the default.
    /// </summary>
    IEnumerable<string> Validate(string key, JsonElement value) => [];

    /// <summary>
    /// What applying <paramref name="value"/> needs its applier to hold beyond
    /// <see cref="Permission"/>: an item that acts with its publisher's authority — a Dynamic Apps
    /// flow using a permissioned action — must be deployed by someone who holds it. The engine
    /// checks before anything is written; <see cref="ApplyAsync"/> may then take them as vouched.
    /// </summary>
    Task<IReadOnlyCollection<string>> PermissionsForAsync(Guid tenantId, string key, JsonElement value, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<string>>([]);

    /// <summary>
    /// Top-level properties of a value this kind merges itself in <see cref="ApplyAsync"/> — a
    /// site's release commit, merged by git — so a change both sides made there is not a conflict
    /// for the reviewer. The engine passes the change's before (<see cref="EnvironmentApplyContext.Before"/>)
    /// and records what the property holds after the write.
    /// </summary>
    IReadOnlyCollection<string> SelfMergedProperties => [];

    /// <summary>
    /// The content (the git tree) of the commit a <see cref="SelfMergedProperties"/> property names
    /// for item <paramref name="key"/>, or null when unknown. One environment's copy of another's
    /// code is a new commit with the same files: the reviewer then sees one value, not a conflict.
    /// </summary>
    Task<string?> ContentOfAsync(Guid tenantId, string key, string commit, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// What the reviewer must know, or decide, before <paramref name="value"/> is applied here as
    /// it stands -- records that still point at a row being taken away -- or null. Shown with the
    /// change; the reviewer's answer comes back as <see cref="EnvironmentApplyContext.Choice"/>.
    /// </summary>
    Task<string?> NoticeAsync(Guid tenantId, string key, JsonElement? value, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// The order to apply one deployment's run of writes of this kind in, as indexes into
    /// <paramref name="writes"/> (a null value deletes): as given, by default. A kind whose items
    /// point at each other puts each after what it points at, and takes items away the other way round.
    /// </summary>
    IReadOnlyList<int> ApplyOrder(IReadOnlyList<(string Key, JsonElement? Value)> writes) => [.. Enumerable.Range(0, writes.Count)];

    /// <summary>
    /// How an item is split into several files in the configuration repository (ADR 0044); null,
    /// the default: one file per item.
    /// </summary>
    IConfigFileCodec? Codec => null;

    /// <summary>
    /// Whether an item's key can change and stay the same item (ADR 0044): a role renamed keeps
    /// who holds it. Such a kind gives each exported item its <see cref="EnvironmentConfigItem.LocalId"/>,
    /// and is asked to rename through <see cref="EnvironmentApplyContext.PreviousKey"/>. False, the
    /// default: keys never change, and a new key is a new item.
    /// </summary>
    bool SupportsRename => false;

    /// <summary>
    /// Keeps a secret an item takes (ADR 0044: <c>${{ secrets.NAME }}</c> in its <c>$secrets</c>)
    /// in the kind's own encrypted store — a plugin instance's named secret, an API connection's
    /// key. Called after <see cref="ApplyAsync"/>, with the environment's value for it. A kind that
    /// keeps no secrets refuses.
    /// </summary>
    Task ApplySecretAsync(Guid tenantId, string key, string name, string value, CancellationToken ct) =>
        throw new EnvironmentConfigException($"A {Kind} item keeps no secrets.");

    /// <summary>Every item of this kind the tenant has.</summary>
    Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Makes the tenant's item <paramref name="key"/> equal <paramref name="value"/>, creating it
    /// when missing; a null value deletes it. Must be idempotent: a migration interrupted halfway
    /// is applied again from the start.
    /// </summary>
    Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct);
}

/// <summary>Who an item is being applied for.</summary>
/// <param name="Held">
/// The permissions the deployer was checked to hold in the receiving environment; null when they
/// hold everything (a platform administrator, the workspace's Owner — who also holds every action
/// on each plugin instance the deployment creates) or no person is behind the write (a new
/// environment copying its source).
/// What an item vouches for must come from here, never be worked out afresh at write time: an
/// earlier write in the same deployment can change what that would say.
/// </param>
public sealed record EnvironmentApplyContext(IReadOnlySet<string>? Held)
{
    /// <summary>The value the change was made from, in the environment it was cut in; null for an add.</summary>
    public JsonElement? Before { get; init; }

    /// <summary>The deployer, when a person is behind the write.</summary>
    public Guid? UserId { get; init; }

    /// <summary>
    /// What the reviewer chose for this change beyond taking it or leaving it out, in answer to its
    /// <see cref="IEnvironmentConfigKind.NoticeAsync"/>: <c>clear-links</c>. Null when nothing.
    /// </summary>
    public string? Choice { get; init; }

    /// <summary>
    /// The item's key before this change renamed it (<see cref="IEnvironmentConfigKind.SupportsRename"/>):
    /// the item there becomes the item at the new key, then takes the value. Null when not a rename.
    /// </summary>
    public string? PreviousKey { get; init; }
}

/// <param name="Key">The natural key, the same in every environment.</param>
/// <param name="Value">What moves between environments.</param>
public sealed record EnvironmentConfigItem(string Key, JsonElement Value)
{
    /// <summary>What a person calls it, for the review screen; the key when absent.</summary>
    public string? Label { get; init; }

    /// <summary>
    /// The row behind it in this environment, for a kind that <see cref="IEnvironmentConfigKind.SupportsRename"/>:
    /// how a key that changed is told from one item taken away and another added. Never part of
    /// the value, never moved.
    /// </summary>
    public Guid? LocalId { get; init; }
}

/// <summary>
/// An item a kind cannot apply in this environment as it stands — what it depends on is missing,
/// or the value breaks this environment's rules. Fails the deployment with
/// <paramref name="reason"/> rather than leaving the item silently different from what was reviewed.
/// </summary>
public sealed class EnvironmentConfigException(string reason) : Exception(reason);

/// <summary>One item another item points at (<see cref="IEnvironmentConfigKind.References"/>).</summary>
/// <param name="Kind">The kind of the item pointed at, e.g. <c>plugins</c>.</param>
/// <param name="Key">Its key in that kind.</param>
/// <param name="Optional">Whether the pointing item still applies without it (a stale grant, an unused binding).</param>
public sealed record ConfigReference(string Kind, string Key, bool Optional = false);
