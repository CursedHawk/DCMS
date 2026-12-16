using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.PluginSdk.Abstractions;

/// <summary>
/// One step of moving an app from one major of its plugin to the next (ADR 0047), declared by the
/// newer build in <see cref="PluginManifest.Upgrades"/>. An app pinned to major 1 of a plugin now
/// at 3 runs the steps from 1 and from 2, in order. Minor and patch releases need none: they are
/// additive within their major.
/// </summary>
public interface IPluginUpgrade
{
    /// <summary>The major this step leaves; it arrives at the next one.</summary>
    int FromMajor { get; }

    /// <summary>The app's configuration in the next major's shape. Pure: called for the dry run too.</summary>
    JsonNode MigrateConfig(JsonNode config) => config;

    /// <summary>
    /// What a person must decide before this app can move (a setting with no safe default, data that
    /// would be dropped): one sentence each. Any answer here stops an automatic upgrade at the end of
    /// support, which switches the app off instead.
    /// </summary>
    IReadOnlyList<string> NeedsDecision(JsonNode config) => [];

    /// <summary>
    /// Moves the app's own data, through its contracts (its storage, its tables). Runs before the
    /// new configuration and version are saved, and again if a later step fails and the upgrade is
    /// retried: it must be safe to run twice.
    /// </summary>
    Task MigrateDataAsync(IPluginContext context, CancellationToken ct) => Task.CompletedTask;
}
