namespace Dcms.Shared.Data;

/// <summary>
/// Marks a migration that drops or renames what plugin <see cref="PluginId"/> read before
/// <see cref="MinVersion"/> (ADR 0047). Older majors run beside the current one and share its
/// tables, so the migrator refuses to apply it while any app is pinned below that version or such
/// a version is still supported: expand first, contract once no supported version reads the old shape.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class DropsPluginSchemaAttribute(string pluginId, string minVersion) : Attribute
{
    public string PluginId { get; } = pluginId;
    public string MinVersion { get; } = minVersion;
}
