extern alias JobsWorkerApp;
extern alias AdminApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments;
using JobsWorkerApp::Dcms.AdminApi.Environments;
using Dcms.IntegrationTests.Cms;
using Dcms.Shared.Data.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.DynamicApps;

/// <summary>
/// System tables (epic #709): the rows of a table the app needs to work deploy with it, one item
/// each -- added, changed, paired with a row of the same name the receiving environment made
/// itself, taken away only when nothing there points at them or the reviewer chooses to clear
/// those links -- and the environment's locks decide whether they change there directly. The rows
/// of every other table stay where they were made.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class SystemTableDeploymentTests(ContentFlowFixture fixture)
{
    private const string Model = """
        [ { "op": "create", "type": "table", "value": { "apiName": "categories", "displayName": "Category", "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "required": true } ] } },
          { "op": "create", "type": "table", "value": { "apiName": "leave_types", "displayName": "Leave type", "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "required": true }, { "apiName": "days", "displayName": "Days", "type": "integer" } ] } },
          { "op": "create", "type": "table", "value": { "apiName": "employees", "displayName": "Employee", "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "required": true } ] } },
          { "op": "create", "type": "relationship", "value": { "apiName": "category", "sourceTableId": "leave_types", "targetTableId": "categories" } },
          { "op": "create", "type": "relationship", "value": { "apiName": "leave_type", "sourceTableId": "employees", "targetTableId": "leave_types" } } ]
        """;

    private sealed class Env(AppHarness app, ContentFlowFixture fixture, CancellationToken ct)
    {
        public Guid Prod, Dev;
        public string DevSlug => $"{app.Tenant}/development";

        public async Task<JsonElement> As(HttpMethod method, string url, string tenant, object? body = null)
        {
            var res = await app.Admin.SendAsync(AppHarness.Req(method, url, app.Owner, tenant, body: body), ct);
            res.IsSuccessStatusCode.Should().BeTrue($"{method} {url}: {await res.Content.ReadAsStringAsync(ct)}");
            return res.Content.Headers.ContentLength == 0 ? default : await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        public Task<HttpResponseMessage> Send(HttpMethod method, string url, string tenant, object? body = null) =>
            app.Admin.SendAsync(AppHarness.Req(method, url, app.Owner, tenant, body: body), ct);

        public async Task PublishAsync(string tenant, string operations)
        {
            var hash = (await As(HttpMethod.Get, "/api/admin/plugins/crm/_model", tenant)).GetProperty("hash").GetString();
            var draft = await As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", tenant,
                new { expectedHash = hash, operations = AppHarness.Operations(operations) });
            await As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/publish", tenant,
                new { expectedHash = draft.GetProperty("draft").GetProperty("hash").GetString() });
        }

        public async Task<string> AddAsync(string tenant, string table, object values) =>
            (await As(HttpMethod.Post, $"/api/admin/plugins/crm/_records/{table}", tenant, values)).GetProperty("id").GetString()!;

        public async Task<List<JsonElement>> RowsAsync(string tenant, string table) =>
            (await As(HttpMethod.Get, $"/api/admin/plugins/crm/_records/{table}?pageSize=100", tenant)).GetProperty("items").EnumerateArray().ToList();

        public async Task<Guid> CutAsync(string name) =>
            (await As(HttpMethod.Post, "/api/admin/environments/migrations", DevSlug, new { name })).GetProperty("migrationId").GetGuid();

        public async Task Engine(Func<EnvironmentMigrator, TenantEnvironment, TenantEnvironment, Task> act)
        {
            using var scope = fixture.Admin.Services.CreateScope();
            await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>(),
                await Environments.EnvironmentTarget.LoadAsync(fixture.Admin.Services, Prod, Prod),
                await Environments.EnvironmentTarget.LoadAsync(fixture.Admin.Services, Prod, Dev));
        }

        public static async Task<Env> CreateAsync(AppHarness app, ContentFlowFixture fixture, CancellationToken ct)
        {
            var env = new Env(app, fixture, ct);
            env.Dev = (await env.As(HttpMethod.Post, "/api/admin/environments", app.Tenant, new { name = "development" })).GetProperty("id").GetGuid();
            env.Prod = (await env.As(HttpMethod.Get, "/api/admin/environments", app.Tenant)).GetProperty("workspaceId").GetGuid();
            // This fixture runs job lanes: wait for the copy job, not its first kind.
            for (var i = 0; i < 200; i++)
            {
                var jobs = await env.As(HttpMethod.Get, "/api/admin/jobs?pageSize=20", app.Tenant);
                if (jobs.GetProperty("items").EnumerateArray().Any(j => j.GetProperty("kind").GetString() == "environments.copy"
                        && j.GetProperty("status").GetString() == "Succeeded"))
                {
                    break;
                }
                await Task.Delay(100, ct);
            }
            return env;
        }
    }

    private static string Name(JsonElement row) => row.GetProperty("name").GetString()!;

    [DockerFact]
    public async Task A_system_tables_rows_deploy_are_paired_changed_and_taken_away_only_when_nothing_points_at_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.PublishAsync(Model, ct);
        var env = await Env.CreateAsync(app, fixture, ct);
        var prod = app.Tenant;
        var applier = new EnvironmentApplier(app.Owner, false);

        // Made in each environment on its own, after the copy: production's own "Sick leave",
        // which an employee there points at, and development's rows of the app it develops.
        var prodSick = await env.AddAsync(prod, "leave_types", new { name = "Sick leave", days = 5 });
        var ada = await env.AddAsync(prod, "employees", new { name = "Ada", leave_type = prodSick });
        var paid = await env.AddAsync(env.DevSlug, "categories", new { name = "Paid" });
        await env.AddAsync(env.DevSlug, "leave_types", new { name = "Sick leave", days = 10 });
        var vacation = await env.AddAsync(env.DevSlug, "leave_types", new { name = "Vacation", days = 25, category = paid });
        await env.AddAsync(env.DevSlug, "employees", new { name = "Bob" });

        // Development makes them system tables; the deployment brings the model, then the rows.
        await env.PublishAsync(env.DevSlug, """
            [ { "op": "update", "type": "table", "target": "categories", "value": { "system": true } },
              { "op": "update", "type": "table", "target": "leave_types", "value": { "system": true } } ]
            """);
        var first = await env.CutAsync("Leave types");
        await env.Engine((m, target, source) => m.ApplyAsync(target, source, first, new Dictionary<string, string>(), applier, ct));

        var types = await env.RowsAsync(prod, "leave_types");
        types.Select(Name).Should().BeEquivalentTo(["Sick leave", "Vacation"], "production's own Sick leave is paired, not doubled");
        var sick = types.Single(t => Name(t) == "Sick leave");
        sick.GetProperty("id").GetString().Should().Be(prodSick, "what points at it here keeps pointing");
        sick.GetProperty("days").GetInt32().Should().Be(10, "the deployed values win");
        var prodPaid = (await env.RowsAsync(prod, "categories")).Single().GetProperty("id").GetString();
        types.Single(t => Name(t) == "Vacation").GetProperty("category").GetString().Should().Be(prodPaid, "a lookup lands on the row here");
        (await env.RowsAsync(prod, "employees")).Select(Name).Should().Equal("Ada");
        (await env.As(HttpMethod.Get, "/api/admin/environments/changes", prod)).EnumerateArray()
            .Should().BeEmpty("what the deployment wrote is not production's own change");

        // Changed and taken away in development; production's Ada still points at Sick leave.
        var devSick = (await env.RowsAsync(env.DevSlug, "leave_types")).Single(t => Name(t) == "Sick leave").GetProperty("id").GetString();
        await env.As(HttpMethod.Patch, $"/api/admin/plugins/crm/_records/leave_types/{vacation}", env.DevSlug, new { name = "Holiday" });
        await env.As(HttpMethod.Delete, $"/api/admin/plugins/crm/_records/leave_types/{devSick}", env.DevSlug);
        var second = await env.CutAsync("Holiday, no sick leave");

        List<PendingMigration> pending = [];
        await env.Engine(async (m, target, source) => pending = await m.PendingAsync(target, source, ct));
        var removal = pending.Single().Changes.Single(c => c.Change.Kind == "dynamic-apps-data" && c.Change.After is null);
        removal.Notice.Should().Contain("1 employees record(s) still point at it through 'leave_type'");

        // Refused as a whole unless the reviewer says to clear the links: nothing is written.
        var refused = () => env.Engine((m, target, source) => m.ApplyAsync(target, source, second, new Dictionary<string, string>(), applier, ct));
        (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Detail.Should().Contain("still point at it");
        (await env.RowsAsync(prod, "leave_types")).Select(Name).Should().BeEquivalentTo(["Sick leave", "Vacation"]);

        await env.Engine((m, target, source) => m.ApplyAsync(target, source, second,
            new Dictionary<string, string> { [$"{second}/{removal.Change.Id}"] = EnvironmentMigrator.ClearLinks }, applier, ct));
        (await env.RowsAsync(prod, "leave_types")).Select(Name).Should().Equal("Holiday");
        var adaNow = await env.As(HttpMethod.Get, $"/api/admin/plugins/crm/_records/employees/{ada}", prod);
        (adaNow.TryGetProperty("leave_type", out var link) ? link.ValueKind : JsonValueKind.Null)
            .Should().Be(JsonValueKind.Null, "the reviewer chose to clear what pointed at the row");

        // Production leaves the rows to deployments: changed there, they are refused; the
        // ordinary tables are not affected.
        await env.As(HttpMethod.Put, $"/api/admin/environments/{env.Prod}/policies", prod,
            new[] { new { kind = "dynamic-apps-data", itemKey = (string?)null, mode = "managed" } });
        (await env.Send(HttpMethod.Post, "/api/admin/plugins/crm/_records/leave_types", prod, new { name = "Local" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        await env.AddAsync(prod, "employees", new { name = "Cy" });

        // The last deployment rolls back: Sick leave comes back, Holiday is Vacation again.
        await env.Engine((m, target, _) => m.RollbackAsync(target, second, new Dictionary<string, string>(), applier, ct));
        (await env.RowsAsync(prod, "leave_types")).Select(Name).Should().BeEquivalentTo(["Sick leave", "Vacation"]);
    }

    [DockerFact]
    public async Task A_system_table_requires_lookups_only_to_system_tables_and_is_held_to_its_row_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.PublishAsync(Model, ct);
        var env = await Env.CreateAsync(app, fixture, ct);
        var prod = app.Tenant;

        // leave_types looks up categories, optionally: a system leave_types may (an empty lookup, or
        // a row every environment has); made required, it would tie each row to one environment.
        async Task<HttpResponseMessage> PublishAsync(string operations)
        {
            var hash = (await env.As(HttpMethod.Get, "/api/admin/plugins/crm/_model", prod)).GetProperty("hash").GetString();
            var draft = await env.As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", prod,
                new { expectedHash = hash, operations = AppHarness.Operations(operations) });
            return await env.Send(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/publish", prod,
                new { expectedHash = draft.GetProperty("draft").GetProperty("hash").GetString() });
        }
        (await PublishAsync("""[ { "op": "update", "type": "table", "target": "leave_types", "value": { "system": true } } ]"""))
            .IsSuccessStatusCode.Should().BeTrue("an optional lookup to an ordinary table can stay empty");
        var required = await PublishAsync("""
            [ { "op": "update", "type": "relationship", "target": "leave_types.category", "value": { "required": true, "onDelete": "restrict" } } ]
            """);
        required.IsSuccessStatusCode.Should().BeFalse();
        (await required.Content.ReadAsStringAsync(ct)).Should().Contain("a required lookup may only point at a system table");

        // The limit holds when a table becomes one, and for every row added after.
        await using (var scope = fixture.Admin.Services.CreateAsyncScope())
        {
            var tenancy = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            var tenant = await tenancy.Tenants.FindAsync([env.Prod.ToString()], ct);
            tenant!.LimitsJson = TenantLimits.Serialize(new Dictionary<string, long?> { [TenantLimits.DataSystemTableRows] = 2 });
            await tenancy.SaveChangesAsync(ct);
        }
        (fixture.Admin.Services.GetRequiredService<ITenantLimits>() as TenantLimitsReader)?.Evict(env.Prod);
        await env.AddAsync(prod, "categories", new { name = "A" });
        await env.AddAsync(prod, "categories", new { name = "B" });
        await env.AddAsync(prod, "categories", new { name = "C" });
        var tooMany = await env.As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", prod, new
        {
            expectedHash = (await env.As(HttpMethod.Get, "/api/admin/plugins/crm/_model", prod)).GetProperty("hash").GetString(),
            operations = AppHarness.Operations("""[ { "op": "update", "type": "table", "target": "categories", "value": { "system": true } } ]"""),
        });
        var refused = await env.Send(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/publish", prod,
            new { expectedHash = tooMany.GetProperty("draft").GetProperty("hash").GetString() });
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("a system table holds at most 2");
    }
}
