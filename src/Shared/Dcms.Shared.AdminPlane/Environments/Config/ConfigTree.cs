using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.PluginSdk.Abstractions;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// Where each item's files are in a configuration repository: an item's id (the same in every
/// environment) by its kind and key, and each file's path by its <see cref="ConfigTree.FileKey"/>.
/// Kept between writes so a file stays where it is — paths are free, only ids identify.
/// </summary>
public sealed class ConfigLayout
{
    public Dictionary<(string Kind, string Key), Guid> Ids { get; } = [];
    public Dictionary<string, string> Paths { get; } = new(StringComparer.Ordinal);
}

/// <param name="Items">What the files hold, as <see cref="EnvironmentMigrator.ExportAsync"/> gives it.</param>
/// <param name="Layout">Where each item and part was found.</param>
/// <param name="Errors">Each file that could not be read, as <c>path: reason</c>; the items it belongs to are left out.</param>
public sealed record ConfigTreeRead(
    Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Items,
    ConfigLayout Layout,
    IReadOnlyList<string> Errors);

/// <summary>
/// A workspace's configuration as files (ADR 0044) and back. Each item is one JSON object —
/// <c>{"kind", "id", "key", "label"?, "spec"}</c> — at a path of its own choosing; a kind with an
/// <see cref="IConfigFileCodec"/> adds files for its parts, each <c>{"kind", "id", "of", "spec"}</c>.
/// Reading walks every <c>*.json</c> and identifies by <c>kind</c> and <c>id</c>, never by path,
/// so files can be moved and renamed freely. Writing is canonical — object keys sorted in every
/// spec, two-space indent, LF, a final newline — so the same configuration is the same bytes.
/// </summary>
/// <param name="include">
/// Which items belong in git at all (GC5.1: the content opted in); null for every item. What it
/// leaves out is neither written nor read, so narrowing it never reads as a removal.
/// </param>
public sealed class ConfigTree(IEnumerable<IEnvironmentConfigKind> kinds, Func<string, string, bool>? include = null)
{
    private readonly Dictionary<string, IEnvironmentConfigKind> _kinds = kinds.ToDictionary(k => k.Kind, StringComparer.Ordinal);

    private static readonly JsonWriterOptions Writing = new()
    {
        Indented = true,
        NewLine = "\n",
        // Readable in a diff; never served as HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>A file's key in <see cref="ConfigLayout.Paths"/>: an item's id, or a part's item and id.</summary>
    public static string FileKey(Guid item, Guid? part = null) => part is { } p ? $"{item:D}/{p:D}" : item.ToString("D");

    /// <summary>
    /// The files holding <paramref name="items"/>, by path. A file <paramref name="layout"/> knows
    /// keeps its path; a new one gets a default and its id, both recorded in <paramref name="layout"/>.
    /// </summary>
    public SortedDictionary<string, byte[]> Encode(
        IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> items, ConfigLayout layout)
    {
        if (include is not null) items = Scoped(items, include);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        // A known file keeps its path; a new one never takes a path a known file has.
        var reserved = new HashSet<string>(layout.Paths.Values, StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        string PathOf(string key, string fallback)
        {
            if (layout.Paths.TryGetValue(key, out var kept) && claimed.Add(kept)) return kept;
            var stem = fallback.EndsWith(".json", StringComparison.Ordinal) ? fallback[..^".json".Length] : fallback;
            var path = $"{stem}.json";
            for (var n = 2; reserved.Contains(path) || !claimed.Add(path); n++) path = $"{stem}-{n}.json";
            return layout.Paths[key] = path;
        }

        foreach (var (kind, byKey) in items.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var codec = _kinds.GetValueOrDefault(kind)?.Codec;
            foreach (var (key, item) in byKey.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                if (!layout.Ids.TryGetValue((kind, key), out var id))
                    layout.Ids[(kind, key)] = id = Guid.CreateVersion7();
                var own = new JsonObject { ["kind"] = kind, ["id"] = id.ToString("D"), ["key"] = key };
                if (item.Label is { } label) own["label"] = label;

                if (codec is null)
                {
                    own["spec"] = Sorted(JsonNode.Parse(item.Value.GetRawText()));
                    files[PathOf(FileKey(id), $"{DefaultFolder(kind, key)}.json")] = Bytes(own);
                    continue;
                }

                var split = codec.Split(item.Value);
                own["spec"] = Sorted(JsonNode.Parse(split.Spec.GetRawText()));
                var path = PathOf(FileKey(id), $"{DefaultFolder(kind, key)}/{codec.ItemFile}");
                files[path] = Bytes(own);
                var folder = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
                foreach (var part in split.Parts)
                {
                    var body = new JsonObject
                    {
                        ["kind"] = part.Kind,
                        ["id"] = part.Id.ToString("D"),
                        ["of"] = id.ToString("D"),
                        ["spec"] = Sorted(JsonNode.Parse(part.Spec.GetRawText())),
                    };
                    var fallback = string.Join('/', new[] { folder, SafePath(part.Path) }.Where(s => s.Length > 0));
                    files[PathOf(FileKey(id, part.Id), fallback)] = Bytes(body);
                }
            }
        }
        return files;
    }

    /// <summary>The items <paramref name="include"/> keeps, kind by kind.</summary>
    public static Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Scoped(
        IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> items, Func<string, string, bool> include) =>
        items.ToDictionary(k => k.Key, k => k.Value.Where(i => include(k.Key, i.Key)).ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal),
            StringComparer.Ordinal);

    /// <summary>
    /// The configuration <paramref name="files"/> hold. Files outside it — without a <c>kind</c>,
    /// not <c>*.json</c>, a <c>README</c>, anything under <c>.dcms/</c> — are ignored; a file that
    /// claims to be configuration and is not is an error, and its item is left out.
    /// </summary>
    /// <summary>
    /// What one item points at (ADR 0045): its kind's <see cref="IEnvironmentConfigKind.References"/>
    /// and the plugin instance <see cref="IEnvironmentConfigKind.InstanceOf"/> names.
    /// </summary>
    public static IEnumerable<ConfigReference> ReferencesOf(IEnvironmentConfigKind kind, string key, JsonElement value) =>
        (kind.InstanceOf(key) is { } slug && kind.Kind != "plugins" ? [new ConfigReference("plugins", slug)] : Array.Empty<ConfigReference>())
        .Concat(kind.References(key, value)).Distinct();

    /// <summary>What each item's kind would refuse in it (<see cref="IEnvironmentConfigKind.Validate"/>), as <c>kind/key: problem</c>.</summary>
    public IEnumerable<string> Invalid(IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> items) =>
        items.Where(k => _kinds.ContainsKey(k.Key)).SelectMany(k => k.Value.SelectMany(i =>
            _kinds[k.Key].Validate(i.Key, ConfigVariables.StandIn(i.Value.Value)).Select(problem => $"{k.Key}/{i.Key}: {problem}")));

    /// <summary>Each item's required reference that <paramref name="items"/> does not hold, as a problem.</summary>
    /// <param name="declared">What a solution's manifest says it takes from elsewhere (<c>kind/key</c>): not missing.</param>
    public IEnumerable<string> MissingReferences(IReadOnlyDictionary<string, Dictionary<string, EnvironmentConfigItem>> items,
        IReadOnlySet<string>? declared = null)
    {
        foreach (var (kindName, entries) in items.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (!_kinds.TryGetValue(kindName, out var kind)) continue;
            foreach (var (key, item) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                foreach (var need in ReferencesOf(kind, key, item.Value).Where(r => !r.Optional))
                {
                    if (!(items.TryGetValue(need.Kind, out var held) && held.ContainsKey(need.Key)) && declared?.Contains($"{need.Kind}/{need.Key}") != true)
                    {
                        yield return $"{kindName} '{key}' needs {need.Kind} '{need.Key}', which is not here";
                    }
                }
            }
        }
    }

    public ConfigTreeRead Decode(IReadOnlyDictionary<string, byte[]> files)
    {
        var errors = new List<string>();
        var layout = new ConfigLayout();
        var owners = new Dictionary<Guid, (string Kind, string Key, string? Label, JsonElement Spec, string Path)>();
        var parts = new Dictionary<Guid, List<(ConfigPart Part, string Path)>>();
        var broken = new HashSet<Guid>();

        foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (!path.EndsWith(".json", StringComparison.Ordinal) || path.StartsWith(".dcms/", StringComparison.Ordinal)
                || name.StartsWith("README", StringComparison.OrdinalIgnoreCase))
                continue;

            JsonObject? body;
            try
            {
                body = JsonNode.Parse(bytes) as JsonObject;
            }
            catch (JsonException e)
            {
                errors.Add($"{path}: not valid JSON ({e.Message})");
                continue;
            }
            if (body?["kind"] is not JsonValue kindNode || !kindNode.TryGetValue<string>(out var kind))
                continue;

            if (!Guid.TryParse(Text(body, "id"), out var id))
            {
                errors.Add($"{path}: \"id\" must be a uuid");
                continue;
            }
            if (body["spec"] is not { } specNode)
            {
                errors.Add($"{path}: \"spec\" is missing");
                continue;
            }
            var spec = JsonSerializer.SerializeToElement(Sorted(specNode));

            if (body.ContainsKey("of"))
            {
                if (!Guid.TryParse(Text(body, "of"), out var of))
                {
                    errors.Add($"{path}: \"of\" must be a uuid");
                    continue;
                }
                var list = parts.TryGetValue(of, out var l) ? l : parts[of] = [];
                if (list.Any(p => p.Part.Kind == kind && p.Part.Id == id))
                {
                    errors.Add($"{path}: a second {kind} {id}");
                    broken.Add(of);
                    continue;
                }
                list.Add((new ConfigPart(kind, id, path, spec), path));
                continue;
            }

            if (!_kinds.ContainsKey(kind))
            {
                errors.Add($"{path}: unknown kind \"{kind}\"");
                continue;
            }
            if (Text(body, "key") is not { Length: > 0 } key)
            {
                errors.Add($"{path}: \"key\" is missing");
                continue;
            }
            if (owners.TryGetValue(id, out var first))
            {
                errors.Add($"{path}: id {id} is also {first.Path}");
                broken.Add(id);
                continue;
            }
            if (owners.FirstOrDefault(o => o.Value.Kind == kind && o.Value.Key == key) is { Value.Path: not null } same)
            {
                errors.Add($"{path}: {kind} \"{key}\" is also {same.Value.Path}");
                broken.Add(same.Key);
                continue;
            }
            owners[id] = (kind, key, Text(body, "label"), spec, path);
        }

        var read = new Dictionary<string, Dictionary<string, EnvironmentConfigItem>>(StringComparer.Ordinal);
        foreach (var (of, list) in parts.Where(p => !owners.ContainsKey(p.Key)))
            errors.AddRange(list.Select(p => $"{p.Path}: part of {of}, which no file is"));

        foreach (var (id, o) in owners.Where(o => !broken.Contains(o.Key)))
        {
            var mine = parts.GetValueOrDefault(id) ?? [];
            var value = o.Spec;
            if (_kinds[o.Kind].Codec is { } codec)
            {
                if (mine.FirstOrDefault(p => !p.Part.Kind.StartsWith($"{o.Kind}/", StringComparison.Ordinal)) is { Path: not null } stray)
                {
                    errors.Add($"{stray.Path}: a {stray.Part.Kind} cannot be part of a {o.Kind}");
                    continue;
                }
                try
                {
                    value = JsonSerializer.SerializeToElement(Sorted(JsonNode.Parse(codec.Join(o.Spec, [.. mine.Select(p => p.Part)]).GetRawText())));
                }
                // A plugin's codec: whatever it throws is this file's error, not the whole read's.
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    errors.Add($"{o.Path}: {e.Message}");
                    continue;
                }
            }
            else if (mine.Count > 0)
            {
                errors.AddRange(mine.Select(p => $"{p.Path}: a {o.Kind} has no parts"));
                continue;
            }

            (read.TryGetValue(o.Kind, out var byKey) ? byKey : read[o.Kind] = new(StringComparer.Ordinal))[o.Key] =
                new EnvironmentConfigItem(o.Key, value) { Label = o.Label };
            layout.Ids[(o.Kind, o.Key)] = id;
            layout.Paths[FileKey(id)] = o.Path;
            foreach (var (part, path) in mine) layout.Paths[FileKey(id, part.Id)] = path;
        }

        return new ConfigTreeRead(include is null ? read : Scoped(read, include), layout, errors);
    }

    /// <summary>A deep copy with every object's keys in ordinal order; arrays keep theirs.</summary>
    public static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray arr => new JsonArray([.. arr.Select(Sorted)]),
        null => null,
        _ => node.DeepClone(),
    };

    private static byte[] Bytes(JsonObject body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Writing)) body.WriteTo(writer);
        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    private static string? Text(JsonObject body, string name) =>
        body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A kind's folder and the key as path segments: <c>dynamic-apps-data/hr/leave_types/…</c>.</summary>
    private static string DefaultFolder(string kind, string key) => $"{SafePath(kind)}/{SafePath(key)}";

    private static string SafePath(string path) => string.Join('/', path.Split('/').Select(segment =>
    {
        var safe = new StringBuilder(segment.Length);
        foreach (var c in segment) safe.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-');
        var s = safe.ToString().Trim('.');
        return s.Length == 0 ? "_" : s;
    }));
}
