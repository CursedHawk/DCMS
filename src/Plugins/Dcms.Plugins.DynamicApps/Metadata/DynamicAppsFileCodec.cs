using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;

namespace Dcms.Plugins.DynamicApps.Metadata;

/// <summary>
/// An application in the configuration repository (ADR 0044): <c>app.json</c> holds its settings
/// and, for each list, the ids of its members in order; each table, relationship, choice set, view
/// and flow is a file of its own under the matching folder, named after its API name and
/// identified by its id — the same in every environment, so renaming one moves its file and keeps
/// its records. A member whose file is added by hand and not yet listed goes at the end.
/// </summary>
public sealed class DynamicAppsFileCodec : IConfigFileCodec
{
    /// <summary>Each list of <see cref="Api.Model.AppConfig"/> split off: its property, its part kind, its folder.</summary>
    private static readonly (string Property, string Part, string Folder)[] Lists =
    [
        ("tables", "table", "tables"),
        ("relationships", "relationship", "relationships"),
        ("choiceSets", "choice-set", "choice-sets"),
        ("views", "view", "views"),
        ("flows", "flow", "flows"),
    ];

    private const string Kind = "dynamic-apps";

    public string ItemFile => "app.json";

    public ConfigSplit Split(JsonElement value)
    {
        var spec = JsonNode.Parse(value.GetRawText())!.AsObject();
        var parts = new List<ConfigPart>();
        foreach (var (property, part, folder) in Lists)
        {
            if (spec[property] is not JsonArray members) continue;
            var ids = new JsonArray();
            foreach (var member in members)
            {
                var id = Guid.Parse(member!["id"]!.GetValue<string>());
                var name = member["apiName"]?.GetValue<string>() is { Length: > 0 } n ? n : id.ToString("D");
                ids.Add(id.ToString("D"));
                parts.Add(new ConfigPart($"{Kind}/{part}", id, $"{folder}/{name}.json", JsonSerializer.SerializeToElement(member)));
            }
            spec[property] = ids;
        }
        return new ConfigSplit(JsonSerializer.SerializeToElement(spec), parts);
    }

    public JsonElement Join(JsonElement spec, IReadOnlyList<ConfigPart> parts)
    {
        var app = JsonNode.Parse(spec.GetRawText())!.AsObject();
        var known = Lists.Select(l => $"{Kind}/{l.Part}").ToHashSet(StringComparer.Ordinal);
        if (parts.FirstOrDefault(p => !known.Contains(p.Kind)) is { } stray)
            throw new EnvironmentConfigException($"{stray.Path}: an application has no part of kind {stray.Kind}");

        foreach (var (property, part, folder) in Lists)
        {
            var mine = parts.Where(p => p.Kind == $"{Kind}/{part}").ToDictionary(p => p.Id);
            if (app[property] is null && mine.Count == 0) continue;

            var listed = app[property] is JsonArray ids
                ? ids.Select(i => Guid.TryParse(i?.GetValue<string>(), out var g)
                    ? g
                    : throw new EnvironmentConfigException($"{property} must list {part} ids")).ToList()
                : [];
            var members = new JsonArray();
            foreach (var id in listed)
            {
                if (!mine.Remove(id, out var found))
                    throw new EnvironmentConfigException($"{property} lists {id}, but no file under {folder}/ is that {part}");
                members.Add(JsonNode.Parse(found.Spec.GetRawText()));
            }
            // Added by hand and not listed yet: after the listed ones, by API name.
            foreach (var extra in mine.Values.OrderBy(p => p.Spec.TryGetProperty("apiName", out var n) ? n.GetString() : null, StringComparer.Ordinal).ThenBy(p => p.Id))
                members.Add(JsonNode.Parse(extra.Spec.GetRawText()));
            app[property] = members;
        }
        return JsonSerializer.SerializeToElement(app);
    }
}
