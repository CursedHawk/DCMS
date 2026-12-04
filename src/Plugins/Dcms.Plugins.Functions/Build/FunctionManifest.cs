using Dcms.Shared.Data.Tenancy;
using Dcms.PluginSdk.Abstractions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dcms.Plugins.Functions.Api;

namespace Dcms.Plugins.Functions.Build;

public sealed record FunctionUses(
    IReadOnlyDictionary<string, IReadOnlyList<string>> Tables,
    IReadOnlyList<string> Contracts,
    IReadOnlyList<string> Egress,
    IReadOnlyList<string> Secrets,
    IReadOnlyList<string> Emits)
{
    /// <summary><c>email.send</c>: mail through the platform's queue, in the tenant's name.</summary>
    public bool Email { get; init; }

    /// <summary><c>notifications.raise</c>: who may hear, as the permission members must hold.</summary>
    public IReadOnlyList<string> Notifications { get; init; } = [];

    /// <summary><c>content.get</c> / <c>content.list</c>: published content of the workspace's apps.</summary>
    public bool Content { get; init; }

    /// <summary><c>links.*</c>: apps of other environments, as <c>environment/app</c>, through the links their managers set up.</summary>
    public IReadOnlyList<string> Links { get; init; } = [];
}

/// <summary>One function as a deployment holds it: what <c>defineFunction</c> was given, validated.</summary>
public sealed record FunctionSpec(
    string Name,
    string Runtime,
    string? Description,
    IReadOnlyList<JsonObject> Triggers,
    IReadOnlyList<string> Http,
    FunctionUses Uses,
    int? TimeoutMs,
    int? HeapMb)
{
    /// <summary>The repository file it is defined in, for the editor to open (absent in deployments built before it was kept).</summary>
    public string? File { get; init; }

    /// <summary>The HTTP methods it declared (<c>access.methods</c>), lowercase; none declared is GET and POST.</summary>
    public IReadOnlyList<string> Methods { get; init; } = [];

    /// <summary>What it takes, as JSON Schema, read from its types by the build; null or <c>{}</c> is any JSON.</summary>
    public JsonObject? Input { get; init; }

    /// <summary>What it returns, likewise.</summary>
    public JsonObject? Output { get; init; }

    /// <summary>The methods it answers over HTTP.</summary>
    public IReadOnlyList<string> HttpMethods => Methods.Count > 0 ? Methods : FunctionManifest.DefaultMethods;
}

public sealed record ManifestProblem(string Function, string Message);

/// <summary>
/// Reads and bounds what each function's <c>defineFunction</c> declared (ADR 0029). The
/// definition is the tenant's own data, produced by running its code once in the sandbox, so
/// everything here is checked like any other input: known keys only, shapes, sizes and counts.
/// It is also what the broker later trusts to say what a run may reach, so a typo is an error
/// here rather than a call refused in production.
/// </summary>
public static partial class FunctionManifest
{
    public const string Runtime = "deno-ts";

    /// <summary>C# on .NET's WebAssembly runtime (ADR 0030); <see cref="Runtime"/> is TypeScript's.</summary>
    public const string Dotnet = "dotnet";
    /// <summary>The platform default; a workspace's own is the <c>functions.perApp</c> limit (ADR 0043).</summary>
    public static readonly int MaxFunctions = (int)TenantLimits.Get(TenantLimits.FunctionsPerApp).Default!.Value;

    private static readonly string[] Events = ["form.submitted", "visitor.registered", "user.invited", "user.activated"];
    private static readonly string[] Verbs = ["read", "create", "update", "delete"];

    /// <summary>What an HTTP function answers when it declares no methods: as before methods could be declared.</summary>
    public static readonly IReadOnlyList<string> DefaultMethods = ["get", "post"];
    private static readonly string[] AllMethods = ["get", "post", "put", "patch", "delete"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\.[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex TableName();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,127}$")]
    private static partial Regex Topic();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex AppName();

    [GeneratedRegex(@"^[a-z][a-z0-9.-]{0,63}@\d{1,3}$")]
    private static partial Regex ContractId();

    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$")]
    private static partial Regex Host();

    [GeneratedRegex(@"^[A-Z_][A-Z0-9_]{0,63}$")]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}/[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex LinkName();

    [GeneratedRegex(@"^[a-z][a-z0-9-]*(:[a-z0-9][a-z0-9.-]*){1,3}$")]
    private static partial Regex PermissionKey();

    [GeneratedRegex(@"^(\d{1,4})(m|h|d)$")]
    private static partial Regex Interval();

    [GeneratedRegex(@"^[0-9*,/\-]{1,64}$")]
    private static partial Regex CronField();

    /// <summary>The functions, or every problem found. Definitions are keyed by function name.</summary>
    public static (List<FunctionSpec> Functions, List<ManifestProblem> Problems) Read(IReadOnlyDictionary<string, JsonNode?> definitions, int? maxFunctions = null)
    {
        var functions = new List<FunctionSpec>();
        var problems = new List<ManifestProblem>();
        if (definitions.Count > (maxFunctions ?? MaxFunctions))
        {
            problems.Add(new ManifestProblem("", TenantLimits.Refusal(TenantLimits.FunctionsPerApp, maxFunctions ?? MaxFunctions)));
            return (functions, problems);
        }
        foreach (var (name, definition) in definitions.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            var found = new List<string>();
            var spec = ReadOne(name, definition as JsonObject ?? new JsonObject(), found);
            problems.AddRange(found.Select(p => new ManifestProblem(name, p)));
            if (found.Count == 0)
            {
                functions.Add(spec);
            }
        }
        return (functions, problems);
    }

    /// <summary>
    /// The permissions a deployment of <paramref name="functions"/> needs its deployer to hold
    /// (definer's rights): what its table verbs mean in Dynamic Apps, and the right to secrets a
    /// function could carry off. Contract operations are added where their calls are brokered.
    ///
    /// <para>Plugin permissions are held per instance: this app's own on <paramref name="slug"/>,
    /// a table's on its app. A plugin-wide key left (an event's, a notification audience's, a
    /// contract operation's) means "on any instance": <see cref="Vouch"/> narrows it to the
    /// instances the deployer holds it on.</para>
    /// </summary>
    public static List<string> RequiredPermissions(IEnumerable<FunctionSpec> functions, string slug)
    {
        var required = new SortedSet<string>(StringComparer.Ordinal) { PluginPermissions.ForInstance(FunctionsPermissions.Deploy, slug) };
        foreach (var function in functions)
        {
            foreach (var (table, verbs) in function.Uses.Tables)
            {
                foreach (var verb in verbs)
                {
                    required.Add(PluginPermissions.ForInstance(verb switch
                    {
                        "read" => DataRead,
                        "delete" => DataDelete,
                        _ => DataWrite,
                    }, AppOf(table)));
                }
            }
            if (function.Uses.Secrets.Count > 0)
            {
                required.Add(PluginPermissions.ForInstance(FunctionsPermissions.Secrets, slug));
            }
            // Requests leave the platform: whatever the function reads can go with them.
            if (function.Uses.Egress.Count > 0)
            {
                required.Add(PluginPermissions.ForInstance(FunctionsPermissions.Egress, slug));
            }
            if (function.Uses.Content)
            {
                required.Add(Dcms.Shared.Security.PlatformPermissions.ContentRead);
            }
            // Telling members who hold a permission about something: only someone who holds it.
            foreach (var audience in function.Uses.Notifications)
            {
                required.Add(audience);
            }
            // A trigger hands the function what happened: reading it is a read like any other.
            foreach (var permission in function.Triggers.Select(TriggerPermission).OfType<string>())
            {
                required.Add(permission);
            }
        }
        return [.. required];
    }

    public const string DataRead = "plugin:dynamic-apps:data-read";
    public const string DataWrite = "plugin:dynamic-apps:data-write";
    public const string DataDelete = "plugin:dynamic-apps:data-delete";

    /// <summary>The app of <c>app.table</c>: a Dynamic Apps instance's slug.</summary>
    public static string AppOf(string table) => table.Split('.')[0];

    /// <summary>What a trigger delivers is someone's data: the permission it takes to read it, if any.</summary>
    public static string? TriggerPermission(JsonObject trigger) => trigger["kind"]?.GetValue<string>() switch
    {
        "row" => PluginPermissions.ForInstance(DataRead, AppOf(trigger["table"]?.GetValue<string>() ?? "")),
        "relation" => PluginPermissions.ForInstance(DataRead, AppOf(trigger["relationship"]?.GetValue<string>() ?? "")),
        // What a publish delivers is the revision's number and hash: the model, not its records.
        "app" => PluginPermissions.ForInstance("plugin:dynamic-apps:model-read", trigger["app"]?.GetValue<string>() ?? ""),
        "event" => trigger["name"]?.GetValue<string>() switch
        {
            "form.submitted" => Dcms.Plugins.Forms.Api.FormsPermissions.SubmissionsRead,
            "user.invited" or "user.activated" => Dcms.Plugins.UserAuth.Api.UserAuthPermissions.UsersRead,
            "visitor.registered" => Dcms.Plugins.VisitorAuth.Api.VisitorPermissions.Read,
            _ => null,
        },
        // What browsers publish on that instance's channels (ADR 0037).
        "websocket" => PluginPermissions.ForInstance(Dcms.Plugins.WebSockets.Api.WebSocketsPermissions.Read,
            trigger["instance"]?.GetValue<string>() ?? ""),
        _ => null,
    };

    /// <summary>Whether a live deployment was vouched for what <paramref name="trigger"/> delivers.</summary>
    public static bool MayReceive(JsonObject trigger, IReadOnlyCollection<string> vouched) =>
        TriggerPermission(trigger) is not { } permission || Covers(vouched, permission);

    /// <summary>
    /// Whether a vouched set covers a permission: as is, or a plugin-wide key on some instance
    /// (an event's, an audience's: those are not about one instance).
    /// </summary>
    public static bool Covers(IReadOnlyCollection<string> vouched, string permission) =>
        vouched.Contains(permission) || vouched.Any(k => Dcms.Shared.Security.PlatformPermissions.IsInstanceOf(k, permission));

    /// <summary>
    /// Definer's rights: what of <paramref name="required"/> the deployer holds, and what they lack.
    /// A plugin-wide key is vouched on each instance (of <paramref name="instances"/>) they hold it
    /// on, and lacking only when that is none.
    /// </summary>
    public static async Task<(List<string> Vouched, List<string> Missing)> Vouch(
        IEnumerable<string> required, IEnumerable<(string PluginId, string Slug)> instances, Func<string, Task<bool>> holds)
    {
        var all = instances.ToList();
        var (vouched, missing) = (new SortedSet<string>(StringComparer.Ordinal), new List<string>());
        foreach (var permission in required)
        {
            if (PluginPermissions.TryParse(permission, out var pluginId, out var slug, out _) && slug is null)
            {
                var held = new List<string>();
                foreach (var instance in all.Where(i => i.PluginId == pluginId))
                {
                    var key = PluginPermissions.ForInstance(permission, instance.Slug);
                    if (await holds(key)) held.Add(key);
                }
                if (held.Count == 0) missing.Add(permission);
                vouched.UnionWith(held);
            }
            else if (await holds(permission))
            {
                vouched.Add(permission);
            }
            else
            {
                missing.Add(permission);
            }
        }
        return ([.. vouched], missing);
    }

    public static string Serialize(IEnumerable<FunctionSpec> functions) =>
        JsonSerializer.Serialize(new { functions }, Json);

    public static IReadOnlyList<FunctionSpec> Deserialize(string manifest) =>
        JsonSerializer.Deserialize<ManifestDocument>(manifest, Json)?.Functions ?? [];

    private sealed record ManifestDocument(List<FunctionSpec> Functions);

    private static FunctionSpec ReadOne(string name, JsonObject definition, List<string> problems)
    {
        Known(definition, problems, "", "description", "triggers", "access", "uses", "limits", "handler");

        var description = Text(definition["description"], 500, "description", problems);

        var triggers = new List<JsonObject>();
        foreach (var node in Array(definition["triggers"], 20, "triggers", problems))
        {
            if (node is JsonObject trigger && Trigger(trigger, problems))
            {
                triggers.Add((JsonObject)trigger.DeepClone());
            }
        }

        var http = new List<string>();
        var methods = new List<string>();
        if (definition["access"] is JsonObject access)
        {
            Known(access, problems, "access.", "http", "methods");
            foreach (var method in Strings(access["methods"], 5, "access.methods", problems).Distinct())
            {
                if (AllMethods.Contains(method)) methods.Add(method);
                else problems.Add($"access.methods: '{method}' is not \"get\", \"post\", \"put\", \"patch\" or \"delete\".");
            }
            foreach (var who in Strings(access["http"], 10, "access.http", problems))
            {
                if (who is "public" or "user" or "role" or "apiKey")
                {
                    http.Add(who);
                }
                else
                {
                    problems.Add($"access.http: '{who}' is not \"public\", \"user\", \"role\" or \"apiKey\".");
                }
            }
        }
        else if (definition["access"] is not null)
        {
            problems.Add("access must be an object.");
        }
        if (methods.Count > 0 && http.Count == 0)
        {
            problems.Add("access.methods: say who may call it over HTTP (access.http) too.");
        }

        var tables = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var (contracts, egress, secrets, emits) = (new List<string>(), new List<string>(), new List<string>(), new List<string>());
        var (email, content, notifications, links) = (false, false, new List<string>(), new List<string>());
        if (definition["uses"] is JsonObject uses)
        {
            Known(uses, problems, "uses.", "tables", "contracts", "egress", "secrets", "messages", "email", "notifications", "content", "links");
            email = Flag(uses["email"], "uses.email", problems);
            content = Flag(uses["content"], "uses.content", problems);
            notifications.AddRange(Matching(uses["notifications"], 10, "uses.notifications", PermissionKey(), "a permission such as plugin:dynamic-apps:data-read", problems));
            links.AddRange(Matching(uses["links"], 20, "uses.links", LinkName(), "\"environment/app\"", problems));
            if (uses["tables"] is JsonObject declared)
            {
                if (declared.Count > 50) problems.Add("uses.tables: at most 50 tables.");
                foreach (var (table, verbs) in declared.Take(50))
                {
                    if (!TableName().IsMatch(table))
                    {
                        problems.Add($"uses.tables: '{table}' is not \"app.table\" (the app's address, then the table's API name).");
                        continue;
                    }
                    var allowed = Strings(verbs, 4, $"uses.tables.{table}", problems).Distinct().ToList();
                    if (allowed.FirstOrDefault(v => !Verbs.Contains(v)) is { } bad)
                    {
                        problems.Add($"uses.tables.{table}: '{bad}' is not read, create, update or delete.");
                        continue;
                    }
                    tables[table] = allowed;
                }
            }
            contracts.AddRange(Matching(uses["contracts"], 30, "uses.contracts", ContractId(), "\"name@major\"", problems));
            egress.AddRange(Matching(uses["egress"], 20, "uses.egress", Host(), "a host name such as api.example.com", problems)
                .Select(h => h.ToLowerInvariant()));
            secrets.AddRange(Matching(uses["secrets"], 50, "uses.secrets", SecretName(), "UPPER_SNAKE_CASE", problems));
            if (uses["messages"] is JsonObject messages)
            {
                Known(messages, problems, "uses.messages.", "emit");
                emits.AddRange(Matching(messages["emit"], 50, "uses.messages.emit", Topic(), "a topic such as orders.paid", problems));
            }
        }
        else if (definition["uses"] is not null)
        {
            problems.Add("uses must be an object.");
        }

        int? timeout = null, heap = null;
        if (definition["limits"] is JsonObject limits)
        {
            Known(limits, problems, "limits.", "timeoutMs", "heapMb");
            timeout = Number(limits["timeoutMs"], 100, 300_000, "limits.timeoutMs", problems);
            heap = Number(limits["heapMb"], 32, 256, "limits.heapMb", problems);
        }

        return new FunctionSpec(name, Runtime, description, triggers, http,
            new FunctionUses(tables, contracts.Distinct().ToList(), egress.Distinct().ToList(), secrets.Distinct().ToList(), emits.Distinct().ToList())
            {
                Email = email,
                Content = content,
                Notifications = notifications.Distinct().ToList(),
                Links = links.Distinct().ToList(),
            },
            timeout, heap) { Methods = methods };
    }

    private static readonly HashSet<string> SchemaKeywords =
        ["type", "properties", "required", "items", "additionalProperties", "enum", "format", "description", "anyOf"];

    /// <summary>
    /// A schema the build read from a function's types, if it is one this platform writes and
    /// checks: only its own keywords, bounded. Anything else is null, so the function is
    /// described and called as taking any JSON, as before schemas were read.
    /// </summary>
    public static JsonObject? Schema(JsonNode? node)
    {
        if (node is not JsonObject schema || schema.Count == 0 || schema.ToJsonString().Length > 32_000) return null;
        return Valid(schema, 0) ? (JsonObject)schema.DeepClone() : null;

        static bool Valid(JsonNode? node, int depth) => node switch
        {
            JsonObject o when depth <= 10 => o.All(p => SchemaKeywords.Contains(p.Key) && p.Key switch
            {
                "properties" => p.Value is JsonObject props && props.All(q => q.Key.Length <= 128 && Valid(q.Value, depth + 1)),
                "items" or "additionalProperties" => Valid(p.Value, depth + 1),
                "anyOf" => p.Value is JsonArray any && any.All(a => Valid(a, depth + 1)),
                _ => true,
            }),
            _ => false,
        };
    }

    private static bool Flag(JsonNode? node, string where, List<string> problems)
    {
        if (node is null) return false;
        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        problems.Add($"{where} is true or false.");
        return false;
    }

    private static bool Trigger(JsonObject trigger, List<string> problems)
    {
        var kind = Text(trigger["kind"], 32, "trigger.kind", problems);
        var count = problems.Count;
        switch (kind)
        {
            case "row":
                Known(trigger, problems, "on.row: ", "kind", "table", "event", "fields");
                if (!TableName().IsMatch(Text(trigger["table"], 128, "on.row table", problems) ?? ""))
                    problems.Add("on.row: the table is \"app.table\" (the app's address, then the table's API name).");
                if (Text(trigger["event"], 16, "on.row event", problems) is not ("created" or "updated" or "deleted"))
                    problems.Add("on.row: the event is created, updated or deleted.");
                _ = Strings(trigger["fields"], 50, "on.row fields", problems);
                break;
            case "relation":
                Known(trigger, problems, "on.relation: ", "kind", "relationship", "event");
                if (!TableName().IsMatch(Text(trigger["relationship"], 128, "on.relation", problems) ?? ""))
                    problems.Add("on.relation: the relationship is \"app.relationship\".");
                if (Text(trigger["event"], 16, "on.relation event", problems) is not ("created" or "deleted"))
                    problems.Add("on.relation: the event is created or deleted.");
                break;
            case "app":
                Known(trigger, problems, "on.app: ", "kind", "app", "event");
                if (!AppName().IsMatch(Text(trigger["app"], 63, "on.app", problems) ?? ""))
                    problems.Add("on.app: the app is its address, such as crm.");
                if (Text(trigger["event"], 16, "on.app event", problems) is not "published")
                    problems.Add("on.app: the event is published.");
                break;
            case "message":
                Known(trigger, problems, "on.message: ", "kind", "topic");
                if (!Topic().IsMatch(Text(trigger["topic"], 128, "on.message", problems) ?? ""))
                    problems.Add("on.message: a topic is lowercase letters, digits, '.', '_' and '-', such as orders.paid.");
                break;
            case "schedule":
                Known(trigger, problems, "on.schedule: ", "kind", "cron");
                var expression = Text(trigger["cron"], 128, "on.schedule", problems) ?? "";
                var fields = expression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 5 || !fields.All(f => CronField().IsMatch(f)) || Dcms.Plugins.Functions.Runtime.Cron.TryParse(expression) is not { } cron)
                    problems.Add("on.schedule: a cron expression has five fields: minute hour day month weekday.");
                else if (cron.MinGapMinutes() < 5)
                    problems.Add("on.schedule: it may fire at most every 5 minutes.");
                break;
            case "every":
                Known(trigger, problems, "on.every: ", "kind", "interval");
                var match = Interval().Match(Text(trigger["interval"], 16, "on.every", problems) ?? "");
                var minutes = match.Success ? int.Parse(match.Groups[1].Value) * (match.Groups[2].Value switch { "m" => 1, "h" => 60, _ => 1_440 }) : 0;
                if (minutes is < 5 or > 10_080)
                    problems.Add("on.every: an interval such as \"15m\", \"1h\" or \"1d\", between 5 minutes and 7 days.");
                break;
            case "event":
                Known(trigger, problems, "on.event: ", "kind", "name");
                if (!Events.Contains(Text(trigger["name"], 64, "on.event", problems)))
                    problems.Add($"on.event: one of {string.Join(", ", Events)}.");
                break;
            case "websocket":
                Known(trigger, problems, "on.websocket: ", "kind", "instance", "channel");
                if (!AppName().IsMatch(Text(trigger["instance"], 63, "on.websocket instance", problems) ?? ""))
                    problems.Add("on.websocket: the instance is a WebSockets app's address, such as realtime.");
                if (!Dcms.Plugins.WebSockets.Api.ChannelConfig.NamePattern().IsMatch(Text(trigger["channel"], 63, "on.websocket channel", problems) ?? ""))
                    problems.Add("on.websocket: the channel is one of that app's channel names, such as chat.");
                break;
            default:
                problems.Add($"'{kind}' is not a trigger: use on.row, on.relation, on.app, on.message, on.schedule, on.every, on.event or on.websocket.");
                break;
        }
        return problems.Count == count;
    }

    private static void Known(JsonObject node, List<string> problems, string where, params string[] keys)
    {
        foreach (var key in node.Select(p => p.Key).Where(k => !keys.Contains(k)))
        {
            problems.Add($"{where}'{key}' is not something a function declares.");
        }
    }

    private static string? Text(JsonNode? node, int max, string where, List<string> problems)
    {
        if (node is null) return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            problems.Add($"{where} must be text.");
            return null;
        }
        if (text.Length > max) problems.Add($"{where} is at most {max} characters.");
        return text;
    }

    private static int? Number(JsonNode? node, int min, int max, string where, List<string> problems)
    {
        if (node is null) return null;
        if (node is JsonValue value && value.TryGetValue<double>(out var n) && n >= min && n <= max && n == Math.Floor(n))
        {
            return (int)n;
        }
        problems.Add($"{where} is a whole number from {min} to {max}.");
        return null;
    }

    private static IEnumerable<JsonNode?> Array(JsonNode? node, int max, string where, List<string> problems)
    {
        if (node is null) return [];
        if (node is not JsonArray array)
        {
            problems.Add($"{where} must be a list.");
            return [];
        }
        if (array.Count > max) problems.Add($"{where}: at most {max}.");
        return array.Take(max);
    }

    private static List<string> Strings(JsonNode? node, int max, string where, List<string> problems) =>
        Array(node, max, where, problems).Select(item => Text(item, 256, where, problems)).OfType<string>().ToList();

    private static IEnumerable<string> Matching(JsonNode? node, int max, string where, Regex pattern, string shape, List<string> problems)
    {
        var values = Strings(node, max, where, problems).ToList();
        foreach (var bad in values.Where(v => !pattern.IsMatch(v)))
        {
            problems.Add($"{where}: '{bad}' is not {shape}.");
        }
        return values.Where(v => pattern.IsMatch(v));
    }
}
