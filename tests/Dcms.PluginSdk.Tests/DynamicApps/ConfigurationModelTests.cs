using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.DynamicApps.Api.Model;
using Dcms.Plugins.DynamicApps.Metadata;
using Dcms.PluginSdk.Abstractions.Contracts;

namespace Dcms.PluginSdk.Tests.DynamicApps;

/// <summary>
/// The configuration document's pure layer (ADR 0021): change sets, canonical hashing, diffs and
/// validation. No database — everything here is deterministic by construction, which is what
/// lets the revision service and the assistant rely on it.
/// </summary>
public sealed class ConfigurationModelTests
{
    /// <summary>A small CRM built the way the assistant would: one change set, references by api name.</summary>
    private const string Crm = """
        [
          { "op": "create", "type": "choiceSet", "value": { "apiName": "status", "displayName": "Status",
              "options": [ { "value": "active", "label": "Active" }, { "value": "inactive", "label": "Inactive" } ] } },
          { "op": "create", "type": "table", "value": { "apiName": "companies", "displayName": "Company",
              "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "type": "text", "required": true, "sortable": true } ] } },
          { "op": "create", "type": "table", "value": { "apiName": "contacts", "displayName": "Contact",
              "primaryFieldId": "email",
              "fields": [
                { "apiName": "email", "displayName": "Email", "type": "email", "unique": true },
                { "apiName": "status", "displayName": "Status", "type": "choice", "choiceSetId": "status", "default": "active" } ],
              "indexes": [ { "apiName": "by_status", "fieldIds": ["status"] } ] } },
          { "op": "create", "type": "relationship", "value": { "apiName": "company", "kind": "manyToOne",
              "sourceTableId": "contacts", "targetTableId": "companies", "inverseApiName": "contacts" } },
          { "op": "create", "type": "view", "value": { "apiName": "active", "displayName": "Active contacts",
              "tableId": "contacts", "columns": ["email", "company"], "sort": [ { "fieldId": "email" } ] } }
        ]
        """;

    /// <summary>
    /// hr-system, 2026-12-07: apps published before system tables existed showed as changed in
    /// every environment they deployed to, the receiving side having written "system": false.
    /// </summary>
    [Fact]
    public void A_model_saved_before_the_system_flag_reads_the_same_as_one_saved_after()
    {
        var table = new JsonObject { ["id"] = Guid.NewGuid(), ["apiName"] = "notes", ["displayName"] = "Notes", ["fields"] = new JsonArray() };
        var before = new JsonObject { ["tables"] = new JsonArray(table) }.ToJsonString();
        var after = ConfigJson.Canonical(ConfigJson.Parse(before));
        after.Should().NotContain("\"system\"");
        ConfigJson.Canonical(ConfigJson.Parse(after)).Should().Be(after);

        table["system"] = true;
        ConfigJson.Canonical(ConfigJson.Parse(new JsonObject { ["tables"] = new JsonArray(table.DeepClone()) }.ToJsonString()))
            .Should().Contain("\"system\":true");
    }

    /// <summary>
    /// The console's undo builds the change set that takes an edit back from the changes this server
    /// reports. undo.fixture.json is what both sides are held to: undo.test.ts that the console makes
    /// these inverses of these changes, this test that the changes are ours and the inverses work.
    /// </summary>
    [Fact]
    public void Every_kind_of_change_is_undone_by_the_change_set_the_console_makes_for_it()
    {
        var path = Path.Combine(RepoRoot(), "src", "Plugins", "Dcms.Plugins.DynamicApps", "admin", "src", "model", "undo.fixture.json");
        var fixture = JsonNode.Parse(File.ReadAllText(path))!;
        var before = ConfigJson.Parse(fixture["before"]!.ToJsonString());
        ConfigValidator.Validate(before).Should().NotContain(i => i.Severity == IssueSeverity.Error);

        foreach (var example in fixture["cases"]!.AsArray())
        {
            var name = example!["name"]!.GetValue<string>();
            var after = ChangeApplier.Apply(before, Read(example["operations"]!));
            var changes = JsonSerializer.SerializeToNode(ConfigDiff.Between(before, after), ConfigJson.Options);
            JsonNode.DeepEquals(changes, example["changes"]).Should().BeTrue($"the changes of \"{name}\" should be {changes}");

            var undone = ChangeApplier.Apply(after, Read(example["inverse"]!));
            ConfigDiff.Between(before, undone).Should().BeEmpty($"\"{name}\" should be undone");
        }

        static List<ChangeOperation> Read(JsonNode operations) => operations.Deserialize<List<ChangeOperation>>(ConfigJson.Options)!;

        static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dcms.sln"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    [Fact]
    public void The_largest_model_the_validator_allows_fits_in_a_configuration()
    {
        // 100 tables of 200 fields, built 5 tables a change set as the probe does. On vps1 only 80
        // fit under the old 4,000,000-character cap (findings 2026-10-11).
        string[] types = ["text", "integer", "decimal", "boolean", "date", "dateTime", "email", "url", "longText", "json"];
        var config = new AppConfig();
        for (var t = 0; t < ConfigValidator.MaxTables; t += 5)
        {
            var ops = Enumerable.Range(t, 5).Select(i => new ChangeOperation
            {
                Op = "create",
                Type = "table",
                Value = JsonNode.Parse(JsonSerializer.Serialize(new
                {
                    apiName = $"table_{i:000}", displayName = $"Table number {i}", primaryFieldId = "field_000", @public = new { read = "all" },
                    fields = Enumerable.Range(0, ConfigValidator.MaxFieldsPerTable).Select(k => new
                    {
                        apiName = $"field_{k:000}", displayName = $"Field number {k}", type = k == 0 ? "text" : types[k % types.Length],
                        sortable = k < 5, filterable = k < 5, searchable = k == 0,
                    }),
                }))!.AsObject(),
            }).ToList();
            config = ChangeApplier.Apply(config, ops);
        }
        config.Tables.Should().HaveCount(ConfigValidator.MaxTables);
        ConfigValidator.Validate(config).Where(i => i.Severity == IssueSeverity.Error).Should().BeEmpty();
        ConfigJson.ToNode(config).ToJsonString().Length.Should().BeLessThan(ChangeApplier.MaxDocumentChars * 3 / 4,
            "room is left for descriptions, views and flows");
    }

    private static IReadOnlyList<ChangeOperation> Ops(string json) =>
        JsonSerializer.Deserialize<List<ChangeOperation>>(json, ConfigJson.Options)!;

    private static AppConfig Build(string json, AppConfig? from = null) =>
        ChangeApplier.Apply(from ?? new AppConfig(), Ops(json));

    private static IEnumerable<string> Errors(AppConfig config, AppConfig? published = null) =>
        ConfigValidator.Validate(config, published).Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Code);

    [Fact]
    public void A_reference_kept_as_text_is_flagged_so_it_becomes_a_relationship()
    {
        var config = Build("""
            [ { "op": "create", "type": "table", "value": { "apiName": "companies", "displayName": "Company", "fields": [ { "apiName": "name", "displayName": "Name" } ] } },
              { "op": "create", "type": "table", "value": { "apiName": "activities", "displayName": "Activity", "fields": [ { "apiName": "subject", "displayName": "Subject" } ] } },
              { "op": "create", "type": "table", "value": { "apiName": "deals", "displayName": "Deal", "fields": [
                  { "apiName": "company_id", "displayName": "Company" }, { "apiName": "primary_company_id", "displayName": "Primary company" },
                  { "apiName": "activity_id", "displayName": "Activity", "type": "integer" }, { "apiName": "external_id", "displayName": "External" } ] } } ]
            """);
        ConfigValidator.Validate(config).Where(i => i.Code == "reference-as-text").Select(i => i.Path)
            .Should().BeEquivalentTo(["deals.company_id", "deals.primary_company_id", "deals.activity_id"], "external_id names no table");
        ConfigValidator.Validate(config).Where(i => i.Code == "reference-as-text").Should().OnlyContain(i => i.Severity == IssueSeverity.Warning);
    }

    // ------------------------------------------------------------------ applying change sets

    [Fact]
    public void Row_rules_must_follow_real_relationships_to_a_testable_field_of_something_a_user_has()
    {
        var config = Build(Crm + "");
        string Rule(string rule) => $$"""[ { "op": "update", "type": "table", "target": "contacts", "value": { "public": { "rules": [ {{rule}} ] } } } ]""";
        Errors(Build(Rule("""{ "path": ["company"], "field": "name", "matches": "user.email" }"""), config)).Should().BeEmpty();
        Errors(Build(Rule("""{ "path": [], "field": "status", "matches": "user.attribute.team-1", "update": true }"""), config)).Should().BeEmpty();

        Errors(Build(Rule("""{ "path": ["employer"], "field": "name", "matches": "user.email" }"""), config)).Should().Contain("invalid-rule", "no such relationship");
        Errors(Build(Rule("""{ "path": ["company", "contacts", "company", "contacts"], "field": "email", "matches": "user.email" }"""), config))
            .Should().Contain("invalid-rule", "at most three hops");
        Errors(Build(Rule("""{ "path": ["company"], "field": "nope", "matches": "user.email" }"""), config)).Should().Contain("invalid-rule");
        Errors(Build(Rule("""{ "path": [], "field": "email", "matches": "user.role" }"""), config)).Should().Contain("invalid-rule");
        Errors(Build(Rule("""{ "path": [], "field": "email", "matches": "user.email", "read": false }"""), config)).Should().Contain("invalid-rule", "it grants nothing");

        // A rule reading a table the site may write lets the site decide who gets in.
        var writable = Build("""[ { "op": "update", "type": "table", "target": "companies", "value": { "public": { "create": true } } } ]""",
            Build(Rule("""{ "path": ["company"], "field": "name", "matches": "user.email" }"""), config));
        ConfigValidator.Validate(writable).Should().Contain(i => i.Code == "rule-writable" && i.Severity == IssueSeverity.Warning);

        // The permission-table pattern: the rule follows contacts.company back from companies and
        // tests contacts.email. Companies being writable decides nothing (it holds neither); the
        // table holding the link and the field does.
        var permissionTable = Build(
            """[ { "op": "update", "type": "table", "target": "companies", "value": { "public": { "create": true, "rules": [ { "path": ["contacts"], "field": "email", "matches": "user.email", "update": true } ] } } } ]""",
            config);
        ConfigValidator.Validate(permissionTable).Should().NotContain(i => i.Code == "rule-writable");
        ConfigValidator.Validate(Build("""[ { "op": "update", "type": "table", "target": "contacts", "value": { "public": { "create": true } } } ]""", permissionTable))
            .Should().Contain(i => i.Code == "rule-writable" && i.Message.Contains("contacts"));
    }

    [Fact]
    public void A_change_set_resolves_api_names_to_ids_and_builds_a_valid_app()
    {
        var config = Build(Crm);

        Errors(config).Should().BeEmpty();
        var contacts = config.Tables.Single(t => t.ApiName == "contacts");
        var email = contacts.Fields.Single(f => f.ApiName == "email");
        contacts.PrimaryFieldId.Should().Be(email.Id);
        contacts.Fields.Single(f => f.ApiName == "status").ChoiceSetId.Should().Be(config.ChoiceSets.Single().Id);

        var company = config.Relationships.Single();
        company.SourceTableId.Should().Be(contacts.Id);
        company.TargetTableId.Should().Be(config.Tables.Single(t => t.ApiName == "companies").Id);
        config.Views.Single().Columns.Should().Equal(email.Id, company.Id);
        config.Views.Single().Sort.Single().FieldId.Should().Be(email.Id);
    }

    [Fact]
    public void Update_is_a_merge_patch_and_leaves_the_rest_alone()
    {
        var config = Build("""
            [ { "op": "update", "type": "field", "target": "contacts.email",
                "value": { "displayName": "E-mail", "unique": null } } ]
            """, Build(Crm));

        var email = config.Tables.Single(t => t.ApiName == "contacts").Fields.Single(f => f.ApiName == "email");
        email.DisplayName.Should().Be("E-mail");
        email.Unique.Should().BeFalse("null removes the key, and the default is not unique");
        email.Type.Should().Be(FieldType.Email);
    }

    [Theory]
    [InlineData("""[ { "op": "update", "type": "table", "target": "contacts", "value": { "id": "8f0b9a4e-1111-4b1a-9d1e-000000000001" } } ]""", "id never changes")]
    [InlineData("""[ { "op": "update", "type": "table", "target": "contacts", "value": { "fields": [] } } ]""", "field and index operations")]
    [InlineData("""[ { "op": "delete", "type": "field", "target": "contacts.nope" } ]""", "no field 'contacts.nope'")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "x", "displayName": "X", "requried": true } } ]""", "requried")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "x", "displayName": "X", "type": "money" } } ]""", "type")]
    [InlineData("""[ { "op": "rename", "type": "table", "target": "contacts" } ]""", "op must be one of")]
    [InlineData("""[ { "op": "create", "type": "view", "value": { "apiName": "v", "displayName": "V", "tableId": "contacts", "columns": ["nope"] } } ]""", "has no field 'nope'")]
    public void A_bad_operation_is_refused_naming_the_operation(string json, string expected)
    {
        var act = () => Build(json, Build(Crm));

        act.Should().Throw<ContractValidationException>()
            .Which.Message.Should().StartWith("Operation 1 (").And.Contain(expected);
    }

    [Fact]
    public void A_later_operation_failing_names_its_position()
    {
        var act = () => Build("""
            [ { "op": "update", "type": "settings", "value": { "description": "CRM" } },
              { "op": "delete", "type": "table", "target": "nope" } ]
            """, Build(Crm));

        act.Should().Throw<ContractValidationException>().Which.Message.Should().StartWith("Operation 2 (delete table nope)");
    }

    [Fact]
    public void Fields_are_put_in_order_by_naming_every_one_of_them_once()
    {
        var config = Build(Crm);
        string Order(string names) => $$"""[ { "op": "update", "type": "table", "target": "contacts", "value": { "fieldOrder": [ {{names}} ] } } ]""";

        var moved = Build(Order("\"status\", \"email\""), config).Tables.Single(t => t.ApiName == "contacts");
        moved.Fields.Select(f => f.ApiName).Should().Equal("status", "email");
        string Json(FieldDef f) => JsonSerializer.Serialize(f, ConfigJson.Options);
        moved.Fields.Select(Json).Should().BeEquivalentTo(config.Tables.Single(t => t.ApiName == "contacts").Fields.Select(Json), "only their order changed");

        foreach (var wrong in new[] { "\"status\"", "\"status\", \"status\"", "\"status\", \"email\", \"email\"", "\"status\", \"nope\"", "1, 2" })
        {
            FluentActions.Invoking(() => Build(Order(wrong), config)).Should().Throw<Exception>(wrong);
        }
    }

    [Fact]
    public void A_board_is_a_view_grouped_by_a_choice_field_of_its_table()
    {
        string Board(string field) => $$"""[ { "op": "update", "type": "view", "target": "contacts.active", "value": { "boardFieldId": "{{field}}" } } ]""";
        var config = Build(Board("status"), Build(Crm));
        Errors(config).Should().BeEmpty();
        config.Views.Single().BoardFieldId.Should().Be(config.Tables.Single(t => t.ApiName == "contacts").Fields.Single(f => f.ApiName == "status").Id);

        Errors(Build(Board("email"), config)).Should().Contain("invalid-view", "its values are not a fixed set");
        ConfigJson.Canonical(Build(Crm)).Should().NotContain("boardFieldId", "a list reads as it did before boards existed");

        // The field gone, the view is a list again.
        Build("""[ { "op": "delete", "type": "field", "target": "contacts.status" } ]""", config).Views.Single().BoardFieldId.Should().BeNull();
    }

    [Fact]
    public void Deleting_a_field_removes_it_from_indexes_views_and_the_primary_field()
    {
        var config = Build("""
            [ { "op": "delete", "type": "field", "target": "contacts.email" },
              { "op": "delete", "type": "field", "target": "contacts.status" } ]
            """, Build(Crm));

        var contacts = config.Tables.Single(t => t.ApiName == "contacts");
        contacts.Fields.Should().BeEmpty();
        contacts.PrimaryFieldId.Should().BeNull();
        contacts.Indexes.Should().BeEmpty("an index left with no fields goes too");
        config.Views.Single().Columns.Should().Equal(config.Relationships.Single().Id);
        config.Views.Single().Sort.Should().BeEmpty();
    }

    [Fact]
    public void Deleting_a_table_takes_its_views_and_every_relationship_touching_it()
    {
        var config = Build("""[ { "op": "delete", "type": "table", "target": "companies" } ]""", Build(Crm));

        config.Relationships.Should().BeEmpty();
        config.Views.Should().ContainSingle("the view belongs to contacts, which stays");
        config.Views.Single().Columns.Should().HaveCount(1, "the lookup to companies went with the relationship");
        Errors(config).Should().BeEmpty();
    }

    [Fact]
    public void A_caller_supplied_id_is_kept_and_a_reused_one_refused()
    {
        var id = Guid.NewGuid();
        var config = Build($$"""[ { "op": "create", "type": "choiceSet", "value": { "id": "{{id}}", "apiName": "s", "displayName": "S", "options": [ { "value": "a", "label": "A" } ] } } ]""");
        config.ChoiceSets.Single().Id.Should().Be(id);

        var again = () => Build($$"""[ { "op": "create", "type": "table", "value": { "id": "{{id}}", "apiName": "t", "displayName": "T" } } ]""", config);
        again.Should().Throw<ContractValidationException>().Which.Message.Should().Contain("already in use");
    }

    // ------------------------------------------------------------------ bounded work

    private static string BigTable(string apiName, int fields) =>
        $$"""[ { "op": "create", "type": "table", "value": { "apiName": "{{apiName}}", "displayName": "Big", "fields": [ {{string.Join(",",
            Enumerable.Range(0, fields).Select(i => $$"""{ "apiName": "f{{i}}", "displayName": "Field {{i}}" }"""))}} ] } } ]""";

    [Fact]
    public void Assigning_thousands_of_ids_in_one_operation_is_linear()
    {
        // Each new id used to be checked by walking the whole document: 5,000 inline fields took
        // 12.5 million node visits. A regression here is a request that pins a CPU.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var config = Build(BigTable("big", 5_000));
        watch.Stop();

        config.Tables.Single().Fields.Should().HaveCount(5_000);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void A_change_set_or_a_document_beyond_the_size_cap_is_refused()
    {
        var tooBig = () => Build(BigTable("big", 25_000));
        tooBig.Should().Throw<ContractValidationException>().Which.Message.Should().Contain("at most");

        // Each change set fits; the document they add up to does not.
        var config = new AppConfig();
        var grow = () =>
        {
            for (var i = 0; i * 15_000 * 200 <= ChangeApplier.MaxDocumentChars * 2; i++)
            {
                config = Build(BigTable($"part_{i}", 15_000), config);
            }
        };
        grow.Should().Throw<ContractValidationException>().Which.Message.Should().Contain("would exceed");
    }

    // ------------------------------------------------------------------ canonical form and hash

    [Fact]
    public void The_hash_ignores_key_order_but_not_content()
    {
        var config = Build(Crm);
        var shuffled = ConfigJson.Parse(Reversed(ConfigJson.ToNode(config))!.ToJsonString());

        ConfigJson.Hash(shuffled).Should().Be(ConfigJson.Hash(config));
        ConfigJson.Canonical(shuffled).Should().Be(ConfigJson.Canonical(config));
        ConfigJson.Hash(config with { Settings = new AppSettings { Description = "x" } }).Should().NotBe(ConfigJson.Hash(config));
        ConfigJson.Hash(new AppConfig()).Should().Be(ConfigJson.EmptyHash).And.MatchRegex("^[0-9a-f]{64}$");
    }

    private static JsonNode? Reversed(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Reverse().Select(p => KeyValuePair.Create(p.Key, Reversed(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Reversed).ToArray()),
        _ => node?.DeepClone(),
    };

    // ------------------------------------------------------------------ diff

    [Fact]
    public void The_diff_lists_creates_updates_and_deletes_by_path_in_a_stable_order()
    {
        var before = Build(Crm);
        var after = Build("""
            [ { "op": "create", "type": "field", "target": "companies", "value": { "apiName": "revenue", "displayName": "Revenue", "type": "decimal" } },
              { "op": "update", "type": "table", "target": "companies", "value": { "displayName": "Organisation" } },
              { "op": "delete", "type": "view", "target": "contacts.active" } ]
            """, before);

        var changes = ConfigDiff.Between(before, after);

        changes.Select(c => $"{c.Op} {c.ResourceType} {c.Path}").Should().Equal(
            "update table companies",
            "create field companies.revenue",
            "delete view contacts.active");
        changes.Single(c => c.Op == "delete").Destructive.Should().BeTrue();
        changes.Where(c => c.Op != "delete").Should().OnlyContain(c => !c.Destructive);
        ConfigDiff.Between(after, after).Should().BeEmpty();
    }

    [Fact]
    public void Reordering_fields_is_a_change_to_the_table()
    {
        var before = Build(Crm);
        var contacts = before.Tables.Single(t => t.ApiName == "contacts");
        var after = before with
        {
            Tables = before.Tables.Select(t => t.Id == contacts.Id ? t with { Fields = t.Fields.Reverse().ToList() } : t).ToList(),
        };

        ConfigDiff.Between(before, after).Should().ContainSingle()
            .Which.Should().Match<ConfigChange>(c => c.Op == "update" && c.Path == "contacts");
    }

    [Theory]
    [InlineData("""{ "type": "text" }""", true)]       // email -> text: a type change
    [InlineData("""{ "required": true }""", true)]     // a new constraint on rows that exist
    [InlineData("""{ "displayName": "Mail" }""", false)]
    public void Tightening_a_field_is_destructive(string patch, bool destructive)
    {
        var before = Build(Crm);
        var after = Build($$"""[ { "op": "update", "type": "field", "target": "contacts.email", "value": {{patch}} } ]""", before);

        ConfigDiff.Between(before, after).Single().Destructive.Should().Be(destructive);
    }

    [Fact]
    public void A_new_required_field_is_destructive_only_on_a_table_that_already_existed()
    {
        var before = Build(Crm);
        var after = Build("""
            [ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "phone", "displayName": "Phone", "required": true } },
              { "op": "create", "type": "table", "value": { "apiName": "deals", "displayName": "Deal",
                  "fields": [ { "apiName": "title", "displayName": "Title", "required": true } ] } } ]
            """, before);

        var changes = ConfigDiff.Between(before, after);
        changes.Single(c => c.Path == "contacts.phone").Destructive.Should().BeTrue();
        changes.Single(c => c.Path == "deals.title").Destructive.Should().BeFalse();
        changes.Should().NotContain(c => c.ResourceType == "table" && c.Op == "update",
            "adding a field is the field's change, not its table's");
    }

    // ------------------------------------------------------------------ validation

    [Theory]
    [InlineData("""[ { "op": "create", "type": "table", "value": { "apiName": "contacts", "displayName": "Again" } } ]""", "duplicate-api-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "email", "displayName": "Again" } } ]""", "duplicate-api-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "companies", "value": { "apiName": "contacts", "displayName": "Clash with the inverse" } } ]""", "duplicate-api-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "created_at", "displayName": "C" } } ]""", "reserved-api-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "Bad-Name", "displayName": "B" } } ]""", "invalid-api-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "x", "displayName": "" } } ]""", "invalid-display-name")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "kind", "displayName": "K", "type": "choice" } } ]""", "choice-set-required")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "n", "displayName": "N", "type": "integer", "default": 1.5 } } ]""", "invalid-default")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "n", "displayName": "N", "type": "integer", "minimum": 5, "maximum": 1 } } ]""", "invalid-bounds")]
    [InlineData("""[ { "op": "create", "type": "field", "target": "contacts", "value": { "apiName": "n", "displayName": "N", "type": "json", "unique": true } } ]""", "invalid-unique")]
    [InlineData("""[ { "op": "update", "type": "field", "target": "contacts.status", "value": { "default": "archived" } } ]""", "invalid-default")]
    [InlineData("""[ { "op": "create", "type": "relationship", "value": { "apiName": "tags", "kind": "manyToMany", "sourceTableId": "contacts", "targetTableId": "companies" } } ]""", "invalid-relationship")]
    [InlineData("""[ { "op": "create", "type": "relationship", "value": { "apiName": "x", "sourceTableId": "contacts", "targetTableId": "1b8f4f5e-0000-4000-8000-000000000000" } } ]""", "unknown-table")]
    [InlineData("""[ { "op": "create", "type": "relationship", "value": { "apiName": "owner", "sourceTableId": "contacts", "targetTableId": "companies", "required": true, "onDelete": "setNull" } } ]""", "invalid-relationship")]
    [InlineData("""[ { "op": "create", "type": "index", "target": "contacts", "value": { "apiName": "wide", "fieldIds": ["email", "status", "email"] } } ]""", "invalid-index")]
    [InlineData("""[ { "op": "update", "type": "table", "target": "contacts", "value": { "primaryFieldId": "1b8f4f5e-0000-4000-8000-000000000000" } } ]""", "invalid-primary-field")]
    [InlineData("""[ { "op": "create", "type": "view", "value": { "apiName": "active", "displayName": "Dup", "tableId": "contacts" } } ]""", "duplicate-api-name")]
    public void Invalid_configurations_are_reported(string change, string code)
    {
        Errors(Build(change, Build(Crm))).Should().Contain(code);
    }

    [Fact]
    public void Every_issue_is_reported_at_once()
    {
        var config = Build("""
            [ { "op": "create", "type": "table", "value": { "apiName": "Bad", "displayName": "",
                "fields": [ { "apiName": "id", "displayName": "Id" }, { "apiName": "id", "displayName": "Again" } ] } } ]
            """);

        Errors(config).Should().Contain(["invalid-api-name", "invalid-display-name", "reserved-api-name", "duplicate-api-name"]);
    }

    [Fact]
    public void Published_api_names_are_fixed_and_types_only_widen()
    {
        var published = Build(Crm);

        Errors(Build("""[ { "op": "update", "type": "table", "target": "contacts", "value": { "apiName": "people" } } ]""", published), published)
            .Should().Contain("immutable-api-name");
        Errors(Build("""[ { "op": "update", "type": "field", "target": "contacts.email", "value": { "type": "integer" } } ]""", published), published)
            .Should().Contain("incompatible-type-change");
        Errors(Build("""[ { "op": "update", "type": "field", "target": "contacts.email", "value": { "type": "text" } } ]""", published), published)
            .Should().BeEmpty("every email is a valid text");
        Errors(Build("""[ { "op": "update", "type": "relationship", "target": "contacts.company", "value": { "kind": "manyToMany" } } ]""", published), published)
            .Should().Contain("incompatible-relationship-change");

        // Unpublished resources are free to change.
        var draft = Build("""[ { "op": "create", "type": "table", "value": { "apiName": "deals", "displayName": "Deal" } } ]""", published);
        Errors(Build("""[ { "op": "update", "type": "table", "target": "deals", "value": { "apiName": "opportunities" } } ]""", draft), published)
            .Should().BeEmpty();
    }

    [Fact]
    public void Removing_a_published_choice_is_a_warning_not_an_error()
    {
        var published = Build(Crm);
        var draft = Build("""
            [ { "op": "update", "type": "field", "target": "contacts.status", "value": { "default": null } },
              { "op": "update", "type": "choiceSet", "target": "status", "value": { "options": [ { "value": "active", "label": "Active" } ] } } ]
            """, published);

        var issues = ConfigValidator.Validate(draft, published);
        issues.Should().ContainSingle(i => i.Code == "choice-removed").Which.Severity.Should().Be(IssueSeverity.Warning);
        issues.Should().NotContain(i => i.Severity == IssueSeverity.Error);
    }
}
