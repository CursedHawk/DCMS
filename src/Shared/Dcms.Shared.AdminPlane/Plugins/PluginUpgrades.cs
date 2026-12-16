using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Caching;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Security.Agents;
using Dcms.Shared.Messaging;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Plugins;

/// <summary>What upgrading one app would do (ADR 0047): its configuration after the steps, and what stops it.</summary>
/// <param name="Decisions">What a person must decide first; stops an unattended upgrade.</param>
/// <param name="Problems">What stops any upgrade: the migrated configuration does not fit the new version.</param>
public sealed record PluginUpgradePlan(
    Guid InstanceId, string Slug, string PluginId, string From, string To, bool Needed,
    JsonNode? Config, IReadOnlyList<string> Decisions, IReadOnlyList<string> Problems)
{
    public bool Ready(bool unattended) => Needed && Problems.Count == 0 && (!unattended || Decisions.Count == 0);
}

/// <summary>The <c>plugins.upgrade</c> job's input (jobs-worker's PluginUpgradeJob).</summary>
/// <param name="Unattended">Started by the end of support, not a person: a decision to make stops it.</param>
public sealed record PluginUpgradePayload(Guid InstanceId, bool Unattended = false)
{
    public const string Kind = "plugins.upgrade";
}

/// <summary>Why an upgrade did not run, in the plan's words.</summary>
public sealed class PluginUpgradeRefused(PluginUpgradePlan plan)
    : Exception(string.Join(" ", plan.Problems.Concat(plan.Decisions)))
{
    public PluginUpgradePlan Plan { get; } = plan;
}

/// <summary>
/// Moves an app to the version this platform runs (ADR 0047): the plugin's steps for each major
/// left behind (<see cref="PluginManifest.Upgrades"/>) migrate its data, then its configuration,
/// which must fit the new schema; then the app is pinned to the new version. An app the end of
/// support switched off comes back on with it.
///
/// <para>Data steps run first and must be safe to run twice: a step that fails leaves the app's
/// configuration and version as they were, and the upgrade can simply run again.</para>
/// </summary>
public sealed class PluginUpgrades(
    PluginRegistry registry, PluginConfigValidator validator, CmsDbContext db, PluginContextFactory contexts,
    IEventPublisher events, ICacheService cache, DcmsMetrics metrics, ITenantFeatures features)
{
    public async Task<PluginUpgradePlan?> PlanAsync(Guid instanceId, CancellationToken ct) =>
        await db.PluginInstances.AsNoTracking().FirstOrDefaultAsync(p => p.Id == instanceId, ct) is { } instance
            ? Plan(instance)
            : null;

    /// <summary>The plan as an agent may read it: an app's settings only where its AI tools are on, as the app list does.</summary>
    public static PluginUpgradePlan For(System.Security.Claims.ClaimsPrincipal user, PluginUpgradePlan plan, bool aiToolsEnabled) =>
        user.IsAgent() && !aiToolsEnabled ? plan with { Config = null } : plan;

    public PluginUpgradePlan Plan(PluginInstance instance)
    {
        var manifest = registry.Find(instance.PluginId)
                       ?? throw new InvalidOperationException($"Unknown plugin '{instance.PluginId}'.");
        var from = string.IsNullOrEmpty(instance.PluginVersion) ? PluginVersions.Initial : instance.PluginVersion;
        if (PluginVersions.Compare(from, manifest.Version) >= 0)
        {
            return new PluginUpgradePlan(instance.Id, instance.Slug, instance.PluginId, from, manifest.Version, false, null, [], []);
        }

        var config = Parse(instance.ConfigJson);
        var decisions = new List<string>();
        var problems = new List<string>();
        foreach (var step in Steps(manifest, from))
        {
            decisions.AddRange(step.NeedsDecision(config.DeepClone()));
            try
            {
                config = step.MigrateConfig(config.DeepClone());
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException or FormatException)
            {
                problems.Add($"The settings could not be moved from version {step.FromMajor}: {ex.Message}");
                break;
            }
        }
        if (problems.Count == 0 && validator.Validate(manifest.ConfigJsonSchema, config.ToJsonString()) is { Valid: false } invalid)
        {
            problems.AddRange(invalid.Errors.Select(e => $"Its settings do not fit version {manifest.Version}: {e}"));
        }
        return new PluginUpgradePlan(instance.Id, instance.Slug, instance.PluginId, from, manifest.Version, true, config, decisions, problems);
    }

    /// <summary>
    /// Upgrades the app in the tenant and environment in force. <paramref name="unattended"/> (the end
    /// of support) refuses one that needs a decision as well as one that cannot move.
    /// </summary>
    /// <exception cref="PluginUpgradeRefused">The plan stops it; nothing was changed.</exception>
    public async Task<PluginUpgradePlan?> RunAsync(Guid tenantId, Guid instanceId, bool unattended, CancellationToken ct)
    {
        var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == instanceId, ct);
        if (instance is null) return null;
        var plan = Plan(instance);
        if (!plan.Needed) return plan; // a retry after it went through, or another run got there first
        if (!plan.Ready(unattended)) throw new PluginUpgradeRefused(plan);

        var manifest = registry.Find(instance.PluginId)!;
        var context = await contexts.CreateAsync(tenantId, instance.PluginId, Context(instance, plan.Config!, manifest.Version), PluginActor.System, ct);
        foreach (var step in Steps(manifest, plan.From))
        {
            await step.MigrateDataAsync(context, ct);
        }

        instance.ConfigJson = plan.Config!.ToJsonString();
        instance.PluginVersion = manifest.Version;
        // Back on only where enabling it by hand would be allowed: a plugin the platform took away
        // is handed to the availability pass (which switches it on once allowed again), and one
        // whose providers are off stays off.
        var switchedOn = false;
        if (instance.DisabledForUpgrade)
        {
            instance.DisabledForUpgrade = false;
            if (!(await features.GetAsync(tenantId, ct)).PluginAllowed(instance.PluginId))
            {
                instance.DisabledByPlatform = true;
            }
            else if (!instance.DisabledByPlatform)
            {
                var enabled = await db.PluginInstances.AsNoTracking().Where(p => p.Enabled).Select(p => p.PluginId).Distinct().ToListAsync(ct);
                switchedOn = PluginDependencies.Missing(registry, instance.PluginId, enabled).Count == 0;
                instance.Enabled = switchedOn;
            }
        }
        instance.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await PluginInstanceChanges.PublishChange(events, cache, metrics, instance,
            switchedOn ? PluginInstanceChangeKind.Enabled : PluginInstanceChangeKind.Updated, ct);
        return plan;
    }

    /// <summary>The steps from <paramref name="from"/>'s major up to the current one, in order.</summary>
    private static IEnumerable<IPluginUpgrade> Steps(PluginManifest manifest, string from)
    {
        for (var major = PluginVersions.Major(from); major < PluginVersions.Major(manifest.Version); major++)
        {
            if (manifest.Upgrades.FirstOrDefault(u => u.FromMajor == major) is { } step) yield return step;
        }
    }

    private static JsonNode Parse(string json)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static PluginInstanceContext Context(PluginInstance p, JsonNode config, string version) =>
        new(p.Id, p.TenantId, p.PluginId, p.Slug, p.Name, p.Description, JsonDocument.Parse(config.ToJsonString()), p.AiToolsEnabled)
        {
            EnvironmentId = p.EnvironmentId,
            PluginVersion = version,
        };
}
