using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dcms.AdminApi.Environments.Config;

/// <summary>
/// <c>${{ vars.NAME }}</c> and <c>${{ secrets.NAME }}</c> in configuration (ADR 0044). An item's
/// value names variables, each environment resolves them with its own, and the runtime only ever
/// sees the resolved value. A secret is only ever a whole entry of an item's <see cref="SecretsBlock"/>,
/// handed to its kind's own secret store, never written into a value anyone can read back.
/// </summary>
public static partial class ConfigVariables
{
    /// <summary>The top-level property of an item's value holding its secrets: <c>{name: expression}</c>.</summary>
    public const string SecretsBlock = "$secrets";

    /// <summary>A binding's path for the secret <paramref name="name"/>.</summary>
    public static string SecretPath(string name) => $"{SecretsBlock}/{name}";

    [GeneratedRegex(@"\$\{\{\s*(vars|secrets)\.([A-Za-z_][A-Za-z0-9_]{0,63})\s*\}\}")]
    private static partial Regex Expression();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex NameRule();

    public static bool IsName(string name) => NameRule().IsMatch(name);

    /// <summary>The variables a text names: (secret?, name) each.</summary>
    public static IEnumerable<(bool Secret, string Name)> Names(string text) =>
        Expression().Matches(text).Select(m => (m.Groups[1].Value == "secrets", m.Groups[2].Value));

    /// <summary>The value a variable stands in as where none is known: a host name, valid in a URL or as text.</summary>
    public const string StandInValue = "variable.example";

    /// <summary>
    /// <paramref name="value"/> as a check sees it before any environment's variables are known: every
    /// expression replaced by <see cref="StandInValue"/>, its secrets block set aside. What a kind's rules
    /// say of the raw <c>${{ vars.HOST }}</c> is noise; apply checks the value really resolved.
    /// </summary>
    public static JsonElement StandIn(JsonElement value)
    {
        if (!value.GetRawText().Contains("${{", StringComparison.Ordinal)) return value;
        var node = JsonNode.Parse(value.GetRawText());
        if (node is JsonObject obj) obj.Remove(SecretsBlock);
        foreach (var (path, template) in Templates(node)) Set(node!, path, Expression().Replace(template, StandInValue));
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>The secret a whole expression names, or null when it is anything else.</summary>
    public static string? SecretName(string expression)
    {
        var m = Expression().Match(expression.Trim());
        return m.Success && m.Length == expression.Trim().Length && m.Groups[1].Value == "secrets" ? m.Groups[2].Value : null;
    }

    /// <summary>Every string of <paramref name="value"/> (outside its secrets) naming a variable, by JSON pointer.</summary>
    public static List<(string Path, string Template)> Templates(JsonNode? value)
    {
        var found = new List<(string, string)>();
        void Walk(JsonNode? node, string path)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (name, child) in obj)
                    {
                        if (path.Length == 0 && name == SecretsBlock) continue;
                        Walk(child, $"{path}/{Escape(name)}");
                    }
                    break;
                case JsonArray arr:
                    for (var i = 0; i < arr.Count; i++) Walk(arr[i], $"{path}/{i}");
                    break;
                case JsonValue v when v.TryGetValue<string>(out var text) && Expression().IsMatch(text):
                    found.Add((path, text));
                    break;
            }
        }
        Walk(value, "");
        return found;
    }

    /// <summary>
    /// <paramref name="template"/> with each <c>${{ vars.X }}</c> replaced by <paramref name="vars"/>' value.
    /// </summary>
    /// <exception cref="EnvironmentMigrationException">A variable is missing here, or a secret is named outside an item's secrets.</exception>
    public static string Resolve(string template, IReadOnlyDictionary<string, string> vars) =>
        Expression().Replace(template, m =>
        {
            var name = m.Groups[2].Value;
            if (m.Groups[1].Value == "secrets") throw new EnvironmentMigrationException("environments.errors.secretOutsideSecrets", $"secrets.{name}");
            return vars.TryGetValue(name, out var value) ? value
                : throw new EnvironmentMigrationException("environments.errors.missingVariable", $"variable {name} is not set in this environment");
        });

    /// <summary>
    /// <paramref name="value"/> resolved here: its secrets block taken off and returned apart, every
    /// template outside it resolved, and the bindings to keep (path → template).
    /// </summary>
    public static (JsonElement Value, Dictionary<string, string> Secrets, List<(string Path, string Template)> Bindings) Resolve(
        JsonElement value, IReadOnlyDictionary<string, string> vars)
    {
        var node = JsonNode.Parse(value.GetRawText());
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj && obj[SecretsBlock] is { } block)
        {
            if (block is not JsonObject entries) throw new EnvironmentMigrationException("environments.errors.secretsBlock", SecretsBlock);
            foreach (var (name, expression) in entries)
            {
                if (expression is not JsonValue v || !v.TryGetValue<string>(out var text) || SecretName(text) is null)
                {
                    throw new EnvironmentMigrationException("environments.errors.secretsBlock", name);
                }
                secrets[name] = text;
            }
            obj.Remove(SecretsBlock);
        }
        var templates = Templates(node);
        foreach (var (path, template) in templates) Set(node!, path, Resolve(template, vars));
        return (JsonSerializer.SerializeToElement(node), secrets, templates);
    }

    /// <summary>
    /// <paramref name="value"/> as configuration says it: each bound path whose live value is still
    /// what its template resolves to here written as the template again, and the bound secrets as
    /// the secrets block. A path changed by hand since is left as it is: that change is the item's own.
    /// </summary>
    public static JsonElement Template(JsonElement value, IEnumerable<(string Path, string Expression)> bindings,
        IReadOnlyDictionary<string, string> vars)
    {
        var node = JsonNode.Parse(value.GetRawText());
        var changed = false;
        JsonObject? secrets = null;
        foreach (var (path, expression) in bindings.OrderBy(b => b.Path, StringComparer.Ordinal))
        {
            if (path.StartsWith(SecretsBlock + "/", StringComparison.Ordinal))
            {
                secrets ??= [];
                secrets[path[(SecretsBlock.Length + 1)..]] = expression;
                continue;
            }
            if (Get(node, path) is not JsonValue live || !live.TryGetValue<string>(out var text)) continue;
            string resolved;
            try
            {
                resolved = Resolve(expression, vars);
            }
            catch (EnvironmentMigrationException)
            {
                continue; // a variable since removed: what is live is all there is
            }
            if (text != resolved) continue;
            Set(node!, path, expression);
            changed = true;
        }
        if (secrets is not null && node is JsonObject obj)
        {
            obj[SecretsBlock] = secrets;
            changed = true;
        }
        return changed ? JsonSerializer.SerializeToElement(node) : value;
    }

    /// <summary>The node at a JSON pointer, or null.</summary>
    public static JsonNode? Get(JsonNode? node, string path)
    {
        foreach (var segment in Segments(path))
        {
            node = node switch
            {
                JsonObject obj => obj[segment],
                JsonArray arr when int.TryParse(segment, out var i) && i >= 0 && i < arr.Count => arr[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>Sets the string at a JSON pointer that exists.</summary>
    public static void Set(JsonNode root, string path, string value)
    {
        var segments = Segments(path).ToList();
        var parent = Get(root, string.Concat(segments.SkipLast(1).Select(s => "/" + Escape(s))));
        switch (parent)
        {
            case JsonObject obj:
                obj[segments[^1]] = value;
                break;
            case JsonArray arr when int.TryParse(segments[^1], out var i) && i >= 0 && i < arr.Count:
                arr[i] = value;
                break;
            default:
                throw new EnvironmentMigrationException("environments.errors.noSuchPath", path);
        }
    }

    private static IEnumerable<string> Segments(string path) =>
        path.Length == 0 ? [] : path[1..].Split('/').Select(s => s.Replace("~1", "/").Replace("~0", "~"));

    private static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");
}
