using System.Text;
using System.Text.Json;
using Dcms.AdminApi.Environments.Config;
using Dcms.Plugins.DynamicApps.Api.Model;
using Dcms.Plugins.DynamicApps.Metadata;
using Dcms.PluginSdk.Abstractions;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0044: configuration as files — free paths, identity by id, canonical bytes.</summary>
public sealed class ConfigTreeTests
{
    private static readonly Guid Employees = Guid.Parse("0190a000-0000-7000-8000-000000000001");
    private static readonly Guid Leave = Guid.Parse("0190a000-0000-7000-8000-000000000002");

    private readonly ConfigTree _tree = new([
        new StubKind("roles"), new StubKind("plugins"), new StubKind("dynamic-apps-data"),
        new StubKind("dynamic-apps", new DynamicAppsFileCodec()),
    ]);

    [Fact]
    public void Every_kind_round_trips_and_writes_the_same_bytes_again()
    {
        var items = Snapshot();
        var layout = new ConfigLayout();
        var files = _tree.Encode(items, layout);

        var read = _tree.Decode(files);

        Assert.Empty(read.Errors);
        AssertSame(items, read.Items);
        Assert.Equal("Editor", read.Items["roles"]["editor"].Label);
        Assert.Equal(layout.Ids, read.Layout.Ids);
        Assert.Equal(files, _tree.Encode(read.Items, read.Layout));
    }

    [Fact]
    public void Files_are_canonical_and_readable()
    {
        var files = _tree.Encode(Snapshot(), new ConfigLayout());

        Assert.Contains("roles/editor.json", files.Keys);
        Assert.Contains("dynamic-apps/hr/app.json", files.Keys);
        Assert.Contains("dynamic-apps/hr/tables/employees.json", files.Keys);
        Assert.Contains("dynamic-apps-data/hr/leave_types/annual.json", files.Keys);
        // Views share an API name across tables: the second gets a path of its own.
        Assert.Contains("dynamic-apps/hr/views/all.json", files.Keys);
        Assert.Contains("dynamic-apps/hr/views/all-2.json", files.Keys);

        var plugin = Encoding.UTF8.GetString(files["plugins/ga.json"]);
        Assert.EndsWith("}\n", plugin);
        Assert.DoesNotContain("\r", plugin);
        Assert.StartsWith("{\n  \"kind\": \"plugins\",", plugin);
        // Keys sorted inside the spec; text written as it is.
        Assert.True(plugin.IndexOf("\"a\"", StringComparison.Ordinal) < plugin.IndexOf("\"z\"", StringComparison.Ordinal));
        Assert.Contains("Měření", plugin);

        var app = JsonDocument.Parse(files["dynamic-apps/hr/app.json"]).RootElement.GetProperty("spec");
        Assert.Equal([Employees.ToString("D"), Leave.ToString("D")],
            app.GetProperty("tables").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void A_moved_or_renamed_file_is_the_same_item_and_stays_where_it_was_moved()
    {
        var items = Snapshot();
        var files = new Dictionary<string, byte[]>(_tree.Encode(items, new ConfigLayout()));
        Move(files, "roles/editor.json", "people/who-edits.json");
        Move(files, "dynamic-apps/hr/tables/employees.json", "hr-model/staff.json");

        var read = _tree.Decode(files);

        Assert.Empty(read.Errors);
        AssertSame(items, read.Items);
        var again = _tree.Encode(read.Items, read.Layout);
        Assert.Contains("people/who-edits.json", again.Keys);
        Assert.Contains("hr-model/staff.json", again.Keys);
        Assert.DoesNotContain("roles/editor.json", again.Keys);
    }

    [Fact]
    public void A_duplicate_id_is_an_error_and_its_item_is_left_out()
    {
        var files = new Dictionary<string, byte[]>(_tree.Encode(Snapshot(), new ConfigLayout()));
        files["copy/editor.json"] = files["roles/editor.json"];

        var read = _tree.Decode(files);

        Assert.Contains(read.Errors, e => e.StartsWith("roles/editor.json:", StringComparison.Ordinal) && e.Contains("also copy/editor.json"));
        Assert.False(read.Items["roles"].ContainsKey("editor"));
        Assert.True(read.Items["roles"].ContainsKey("viewer"));
    }

    [Fact]
    public void Files_outside_the_configuration_are_ignored_and_broken_ones_named()
    {
        var files = new Dictionary<string, byte[]>(_tree.Encode(Snapshot(), new ConfigLayout()))
        {
            ["README.md"] = "# config"u8.ToArray(),
            ["docs/README.json"] = """{"kind":"roles"}"""u8.ToArray(),
            [".dcms/content.json"] = """{"kind":"roles","id":"x"}"""u8.ToArray(),
            ["notes/package.json"] = """{"name":"x"}"""u8.ToArray(),
            ["bad/syntax.json"] = "{"u8.ToArray(),
            ["bad/kind.json"] = Encoding.UTF8.GetBytes($$"""{"kind":"widgets","id":"{{Guid.NewGuid()}}","key":"w","spec":{} }"""),
            ["bad/id.json"] = """{"kind":"roles","id":"nope","key":"r","spec":{}}"""u8.ToArray(),
            ["bad/part.json"] = Encoding.UTF8.GetBytes($$"""{"kind":"dynamic-apps/view","id":"{{Guid.NewGuid()}}","of":"{{Guid.NewGuid()}}","spec":{} }"""),
        };

        var read = _tree.Decode(files);

        Assert.Equal(["bad/id.json", "bad/kind.json", "bad/part.json", "bad/syntax.json"],
            read.Errors.Select(e => e[..e.IndexOf(':')]).Order(StringComparer.Ordinal));
        AssertSame(Snapshot(), read.Items);
    }

    [Fact]
    public void An_application_split_into_files_joins_back_to_its_canonical_form()
    {
        var codec = new DynamicAppsFileCodec();
        var value = Value(ConfigJson.Canonical(App()));

        var split = codec.Split(value);
        // Parts arrive in any order; the app's lists put them back in theirs.
        var joined = codec.Join(split.Spec, [.. split.Parts.Reverse()]);

        Assert.Equal(ConfigJson.Canonical(App()), ConfigJson.Canonical(ConfigJson.Parse(joined.GetRawText())));
        Assert.Equal(5, split.Parts.Count);
        Assert.All(split.Parts, p => Assert.StartsWith("dynamic-apps/", p.Kind));
    }

    [Fact]
    public void A_listed_member_without_its_file_is_an_error_and_an_unlisted_file_is_added_last()
    {
        var codec = new DynamicAppsFileCodec();
        var split = codec.Split(Value(ConfigJson.Canonical(App())));

        var missing = Assert.Throws<EnvironmentConfigException>(() =>
            codec.Join(split.Spec, [.. split.Parts.Where(p => p.Id != Leave)]));
        Assert.Contains(Leave.ToString("D"), missing.Message);

        var spec = JsonSerializer.SerializeToElement(new { tables = new[] { Leave.ToString("D") } });
        var joined = codec.Join(spec, [.. split.Parts.Where(p => p.Kind == "dynamic-apps/table")]);
        Assert.Equal(["leave_types", "employees"],
            joined.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("apiName").GetString()));
    }

    private static Dictionary<string, Dictionary<string, EnvironmentConfigItem>> Snapshot() => new()
    {
        ["roles"] = new()
        {
            ["editor"] = new("editor", Value("""{"system":false,"permissions":["content:edit","sites:edit"]}""")) { Label = "Editor" },
            ["viewer"] = new("viewer", Value("""{"system":false,"permissions":[]}""")),
        },
        ["plugins"] = new()
        {
            ["ga"] = new("ga", Value("""{"pluginId":"google-analytics","name":"Měření","config":{"z":1,"a":{"y":true,"b":null}}}""")),
        },
        ["dynamic-apps"] = new() { ["hr"] = new("hr", Value(ConfigJson.Canonical(App()))) { Label = "HR" } },
        ["dynamic-apps-data"] = new()
        {
            ["hr/leave_types/annual"] = new("hr/leave_types/annual", Value("""{"name":"Annual leave","days":25}""")),
        },
    };

    private static AppConfig App() => new()
    {
        Settings = new AppSettings { Description = "People" },
        Tables =
        [
            new TableDef
            {
                Id = Employees, ApiName = "employees", DisplayName = "Employees",
                Fields = [new FieldDef { Id = Guid.Parse("0190a000-0000-7000-8000-000000000011"), ApiName = "name", DisplayName = "Name" }],
            },
            new TableDef { Id = Leave, ApiName = "leave_types", DisplayName = "Leave types", System = true },
        ],
        Views =
        [
            new ViewDef { Id = Guid.Parse("0190a000-0000-7000-8000-000000000021"), ApiName = "all", DisplayName = "All", TableId = Employees },
            new ViewDef { Id = Guid.Parse("0190a000-0000-7000-8000-000000000022"), ApiName = "all", DisplayName = "All", TableId = Leave },
        ],
        ChoiceSets = [new ChoiceSetDef { Id = Guid.Parse("0190a000-0000-7000-8000-000000000031"), ApiName = "grade" }],
    };

    private static JsonElement Value(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static void Move(Dictionary<string, byte[]> files, string from, string to)
    {
        files[to] = files[from];
        files.Remove(from);
    }

    private static void AssertSame(
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> expected,
        Dictionary<string, Dictionary<string, EnvironmentConfigItem>> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (kind, items) in expected)
        {
            Assert.Equal(items.Keys.Order(StringComparer.Ordinal), actual[kind].Keys.Order(StringComparer.Ordinal));
            foreach (var (key, item) in items)
                Assert.True(JsonElement.DeepEquals(item.Value, actual[kind][key].Value), $"{kind}/{key} differs");
        }
    }

    [Fact]
    public void A_pushed_tree_with_a_secret_written_into_a_file_is_refused_without_quoting_it()
    {
        var files = _tree.Encode(Snapshot(), new ConfigLayout());
        Assert.Empty(ConfigPushValidator.Problems(_tree, files));

        var leaked = new SortedDictionary<string, byte[]>(files, StringComparer.Ordinal)
        {
            ["plugins/stripe.json"] = Encoding.UTF8.GetBytes("""{"kind":"plugins","id":"0190a000-0000-7000-8000-0000000000aa","key":"stripe","spec":{"Settings":{"apiKey":"sk-live-abcdefghijklmnop1234"}}}"""),
            ["notes.txt"] = Encoding.UTF8.GetBytes("sk-live-abcdefghijklmnop1234 is not configuration"),
        };
        var problem = Assert.Single(ConfigPushValidator.Problems(_tree, leaked));
        Assert.StartsWith("plugins/stripe.json: holds what looks like a secret (an API key)", problem);
        Assert.DoesNotContain("abcdefghijklmnop", problem);

        var unknown = new SortedDictionary<string, byte[]>(files, StringComparer.Ordinal)
        {
            ["x.json"] = Encoding.UTF8.GetBytes("""{"kind":"nope","id":"0190a000-0000-7000-8000-0000000000ab","key":"x","spec":{}}"""),
        };
        Assert.Contains(ConfigPushValidator.Problems(_tree, unknown), p => p.Contains("x.json"));
    }

    [Fact]
    public void An_item_pointing_at_one_the_tree_lacks_is_named()
    {
        var tree = new ConfigTree([new StubKind("plugins"), new AppKind(), new StubKind("roles")]);
        static EnvironmentConfigItem Item(string key) => new(key, JsonSerializer.SerializeToElement(new { }));
        var items = new Dictionary<string, Dictionary<string, EnvironmentConfigItem>>
        {
            ["plugins"] = new() { ["crm"] = Item("crm") },
            ["apps"] = new() { ["crm"] = Item("crm"), ["hr"] = Item("hr") },
        };

        Assert.Equal(["apps 'hr' needs plugins 'hr', which is not here"], tree.MissingReferences(items));
        Assert.Equal([new ConfigReference("plugins", "crm"), new ConfigReference("roles", "admin", Optional: true)],
            ConfigTree.ReferencesOf(new AppKind(), "crm", Item("crm").Value));
    }

    /// <summary>A kind whose items are an instance's (InstanceOf) and grant on a role, optionally.</summary>
    private sealed class AppKind : IEnvironmentConfigKind
    {
        public string Kind => "apps";
        public string? InstanceOf(string key) => key;
        public IEnumerable<ConfigReference> References(string key, JsonElement value) => [new ConfigReference("roles", "admin", Optional: true)];
        public Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
        public Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubKind(string kind, IConfigFileCodec? codec = null) : IEnvironmentConfigKind
    {
        public string Kind => kind;
        public IConfigFileCodec? Codec => codec;
        public Task<IReadOnlyList<EnvironmentConfigItem>> ExportAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
        public Task ApplyAsync(Guid tenantId, string key, JsonElement? value, EnvironmentApplyContext context, CancellationToken ct) => throw new NotSupportedException();
    }
}
