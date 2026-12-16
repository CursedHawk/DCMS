namespace Dcms.Shared.Data.Cms;

/// <summary>
/// One configured, enable-able instance of a plugin for a tenant. Multi-instance
/// plugins have several rows (distinct slugs); the slug is the route segment and
/// the description flows into the generated OpenAPI document.
/// </summary>
public sealed class PluginInstance : EnvironmentEntity
{
    public string PluginId { get; set; } = string.Empty;
    public string PluginVersion { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Plugin configuration as JSON (validated against the manifest schema).</summary>
    public string ConfigJson { get; set; } = "{}";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Switched off because the platform took the plugin away from this workspace (ADR 0043), not
    /// by the workspace: the plugin's data stays, and allowing it again switches it back on.
    /// </summary>
    public bool DisabledByPlatform { get; set; }

    /// <summary>
    /// Switched off because its plugin version's support ended and the upgrade could not run on its
    /// own (ADR 0047): it failed, or needs a person's decision. Its data stays; upgrading it switches
    /// it back on. Not the platform's availability switch, which would turn it back on.
    /// </summary>
    public bool DisabledForUpgrade { get; set; }

    /// <summary>
    /// Whether AI agents (the admin assistant) may use the contract operations this instance
    /// provides. Off by default: a tenant opts each plugin in, and a member's permissions still
    /// decide which of its operations they can reach.
    /// </summary>
    public bool AiToolsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
