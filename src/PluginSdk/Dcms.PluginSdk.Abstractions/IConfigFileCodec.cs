using System.Text.Json;

namespace Dcms.PluginSdk.Abstractions;

/// <summary>
/// How a kind whose items are too large for one readable file splits each into several in a
/// workspace's configuration repository (ADR 0044) — a Dynamic Apps application into its own file
/// plus one per table, view and flow. A kind without one writes each item as one file. Splitting
/// is a matter of files only: <see cref="Join"/> of <see cref="Split"/> is the value again, so the
/// kind's value contract, and what a deployment compares, do not change.
/// </summary>
public interface IConfigFileCodec
{
    /// <summary>The item's own file in its folder, e.g. <c>app.json</c>.</summary>
    string ItemFile { get; }

    /// <summary>The item's own part of <paramref name="value"/> and the parts split off it.</summary>
    ConfigSplit Split(JsonElement value);

    /// <summary>
    /// The value back from the item's own part and its parts, in any order.
    /// </summary>
    /// <exception cref="EnvironmentConfigException">The files do not make a whole item: a part it lists is missing.</exception>
    JsonElement Join(JsonElement spec, IReadOnlyList<ConfigPart> parts);
}

/// <param name="Spec">What stays in the item's own file.</param>
/// <param name="Parts">What goes to files of their own.</param>
public sealed record ConfigSplit(JsonElement Spec, IReadOnlyList<ConfigPart> Parts);

/// <param name="Kind">The part's kind, <c>{item kind}/{part}</c>, e.g. <c>dynamic-apps/table</c>.</param>
/// <param name="Id">Its identity inside the item, the same in every environment; a rename keeps it.</param>
/// <param name="Path">Where a new part's file goes, relative to the item's folder; a part already in the repository stays where it is.</param>
/// <param name="Spec">Its content.</param>
public sealed record ConfigPart(string Kind, Guid Id, string Path, JsonElement Spec);
