extern alias JobsWorkerApp;
extern alias AdminApiApp;

using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments;
using JobsWorkerApp::Dcms.AdminApi.Environments;
using Dcms.IntegrationTests.Cms;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.DynamicApps;

/// <summary>
/// An application's configuration deploys between environments (ADR 0026, 0028) as a published
/// revision in the receiving one, its records untouched.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class EnvironmentDeploymentTests(ContentFlowFixture fixture)
{
    private const string Crm = """
        [ { "op": "create", "type": "table", "value": { "apiName": "companies", "displayName": "Company", "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "required": true } ] } } ]
        """;

    [DockerFact]
    public async Task A_published_application_in_development_is_deployed_to_production()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct, git: true);
        async Task<JsonElement> As(HttpMethod method, string url, string tenant, object? body = null)
        {
            var res = await app.Admin.SendAsync(AppHarness.Req(method, url, app.Owner, tenant, body: body), ct);
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
            return res.Content.Headers.ContentLength == 0 ? default : await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        var dev = (await As(HttpMethod.Post, "/api/admin/environments", app.Tenant, new { name = "development" })).GetProperty("id").GetGuid();
        var prod = (await As(HttpMethod.Get, "/api/admin/environments", app.Tenant)).GetProperty("workspaceId").GetGuid();
        var devSlug = $"{app.Tenant}/development";
        // This fixture runs job lanes: the copy job queued with the environment sets it up. Done is
        // the job finished, not its first kind arrived: building the app while it still runs races
        // its later kinds, which write production's application over it.
        for (var i = 0; i < 200; i++)
        {
            var jobs = await As(HttpMethod.Get, "/api/admin/jobs?pageSize=20", app.Tenant);
            if (jobs.GetProperty("items").EnumerateArray().Any(j => j.GetProperty("kind").GetString() == "environments.copy"
                    && j.GetProperty("status").GetString() == "Succeeded"))
            {
                break;
            }
            await Task.Delay(100, ct);
        }
        await app.ConvertAsync(ct);
        (await As(HttpMethod.Get, "/api/admin/environments/changes", devSlug)).EnumerateArray()
            .Should().BeEmpty("the copy is complete and is the baseline");

        // The application is built in development.
        var hash = (await As(HttpMethod.Get, "/api/admin/plugins/crm/_model", devSlug)).GetProperty("hash").GetString();
        var draft = await As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", devSlug,
            new { expectedHash = hash, operations = AppHarness.Operations(Crm) });
        await As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/publish", devSlug,
            new { expectedHash = draft.GetProperty("draft").GetProperty("hash").GetString() });
        var migration = (await As(HttpMethod.Post, "/api/admin/environments/migrations", devSlug, new { name = "CRM companies" }))
            .GetProperty("migrationId").GetGuid();

        var pending = await As(HttpMethod.Get, $"/api/admin/environments/pending?from={dev}", app.Tenant);
        pending[0].GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetString())
            .Should().Contain("dynamic-apps/crm");

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ApplyAsync(
                await Environments.EnvironmentTarget.LoadAsync(app.Services, prod, prod),
                await Environments.EnvironmentTarget.LoadAsync(app.Services, prod, dev), migration, new Dictionary<string, string>(), new EnvironmentApplier(app.Owner, false), ct);
        }

        var published = await As(HttpMethod.Get, "/api/admin/plugins/crm/_model/published", app.Tenant);
        published.GetProperty("config").GetProperty("tables").EnumerateArray()
            .Select(t => t.GetProperty("apiName").GetString()).Should().Equal("companies");
        published.GetProperty("revision").GetProperty("source").GetString().Should().BeEquivalentTo("import");

        // Once production leaves the application to deployments, it is not changed there directly --
        // not even as a draft, which could never be published and would hold up the next deployment.
        await As(HttpMethod.Put, $"/api/admin/environments/{prod}/policies", app.Tenant,
            new[] { new { kind = "dynamic-apps", itemKey = (string?)null, mode = "managed" } });
        var prodState = await As(HttpMethod.Get, "/api/admin/plugins/crm/_model", app.Tenant);
        prodState.GetProperty("managed").GetBoolean().Should().BeTrue();
        var prodHash = prodState.GetProperty("hash").GetString();
        var change = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", app.Owner, app.Tenant,
            body: new
            {
                expectedHash = prodHash,
                operations = AppHarness.Operations("""[ { "op": "update", "type": "table", "target": "companies", "value": { "displayName": "Firm" } } ]"""),
            }), ct);
        change.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft", app.Owner, app.Tenant, body: new { }), ct))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);

        // Production's policy is production's alone: development still changes the application.
        var devState = await As(HttpMethod.Get, "/api/admin/plugins/crm/_model", devSlug);
        devState.GetProperty("managed").GetBoolean().Should().BeFalse();
        var devHash = devState.GetProperty("hash").GetString();
        await As(HttpMethod.Post, "/api/admin/plugins/crm/_model/draft/changes", devSlug, new
        {
            expectedHash = devHash,
            operations = AppHarness.Operations("""[ { "op": "update", "type": "table", "target": "companies", "value": { "displayName": "Firm" } } ]"""),
        });
    }

    /// <summary>
    /// A deployment that brought a new application rolls back (hr-system, 2026-12-07: "application
    /// cannot be unpublished"): the app is switched off with its data kept, and deploying again
    /// applies cleanly and switches it back on.
    /// </summary>
    [DockerFact]
    public async Task A_deployment_that_brought_a_new_application_rolls_back_and_deploys_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct, git: true);
        async Task<JsonElement> As(HttpMethod method, string url, string tenant, object? body = null)
        {
            var res = await app.Admin.SendAsync(AppHarness.Req(method, url, app.Owner, tenant, body: body), ct);
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
            return res.Content.Headers.ContentLength == 0 ? default : await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        var dev = (await As(HttpMethod.Post, "/api/admin/environments", app.Tenant, new { name = "development" })).GetProperty("id").GetGuid();
        var prod = (await As(HttpMethod.Get, "/api/admin/environments", app.Tenant)).GetProperty("workspaceId").GetGuid();
        var devSlug = $"{app.Tenant}/development";
        for (var i = 0; i < 200; i++)
        {
            var jobs = await As(HttpMethod.Get, "/api/admin/jobs?pageSize=20", app.Tenant);
            if (jobs.GetProperty("items").EnumerateArray().Any(j => j.GetProperty("kind").GetString() == "environments.copy"
                    && j.GetProperty("status").GetString() == "Succeeded"))
            {
                break;
            }
            await Task.Delay(100, ct);
        }
        await app.ConvertAsync(ct);

        // A new application, only in development.
        await As(HttpMethod.Post, "/api/admin/plugins/instances", devSlug, new { pluginId = "dynamic-apps", slug = "hr", name = "HR", config = "{}" });
        var hash = (await As(HttpMethod.Get, "/api/admin/plugins/hr/_model", devSlug)).GetProperty("hash").GetString();
        var draft = await As(HttpMethod.Post, "/api/admin/plugins/hr/_model/draft/changes", devSlug,
            new { expectedHash = hash, operations = AppHarness.Operations(Crm) });
        await As(HttpMethod.Post, "/api/admin/plugins/hr/_model/draft/publish", devSlug,
            new { expectedHash = draft.GetProperty("draft").GetProperty("hash").GetString() });
        var migration = (await As(HttpMethod.Post, "/api/admin/environments/migrations", devSlug, new { name = "HR" }))
            .GetProperty("migrationId").GetGuid();

        var target = await Environments.EnvironmentTarget.LoadAsync(app.Services, prod, prod);
        var source = await Environments.EnvironmentTarget.LoadAsync(app.Services, prod, dev);
        async Task Engine(Func<EnvironmentMigrator, Task> act)
        {
            using var scope = app.Services.CreateScope();
            await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
        }
        async Task<bool?> HrEnabled() => (await As(HttpMethod.Get, "/api/admin/plugins/instances", app.Tenant)).EnumerateArray()
            .Where(i => i.GetProperty("slug").GetString() == "hr").Select(i => (bool?)i.GetProperty("enabled").GetBoolean()).FirstOrDefault();
        var applier = new EnvironmentApplier(app.Owner, false);
        await Engine(m => m.ApplyAsync(target, source, migration, new Dictionary<string, string>(), applier, ct));
        (await HrEnabled()).Should().BeTrue();

        await Engine(m => m.RollbackAsync(target, migration, new Dictionary<string, string>(), applier, ct));
        (await HrEnabled()).Should().BeFalse("an app a rollback takes away is switched off, its data kept");
        (await As(HttpMethod.Get, "/api/admin/environments/changes", app.Tenant)).EnumerateArray()
            .Should().BeEmpty("what the rollback left is not production's own change to cut");

        List<PendingMigration> pending = [];
        await Engine(async m => pending = await m.PendingAsync(target, source, ct));
        pending.Single().Changes.Should().OnlyContain(c => c.Outcome == ChangeOutcome.Apply || c.Outcome == ChangeOutcome.Already,
            "nobody in production touched what the rollback left");
        await Engine(m => m.ApplyAsync(target, source, migration, new Dictionary<string, string>(), applier, ct));
        (await HrEnabled()).Should().BeTrue();
        (await As(HttpMethod.Get, "/api/admin/plugins/hr/_model/published", app.Tenant)).GetProperty("config").GetProperty("tables")
            .EnumerateArray().Select(t => t.GetProperty("apiName").GetString()).Should().Equal("companies");
    }

    /// <summary>
    /// A field that took over another's values (copyFrom) keeps the instruction in its published
    /// model; a new environment has no such field to copy from, and is made all the same.
    /// </summary>
    [DockerFact]
    public async Task An_application_whose_field_took_over_anothers_values_copies_into_a_new_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.PublishAsync("""
            [ { "op": "create", "type": "table", "value": { "apiName": "accounts", "displayName": "Account", "primaryFieldId": "name",
                  "fields": [ { "apiName": "name", "displayName": "Name", "required": true }, { "apiName": "rating", "displayName": "Rating" } ] } } ]
            """, ct);
        await app.PublishAsync("""
            [ { "op": "create", "type": "field", "target": "accounts", "value": { "apiName": "account_rating", "displayName": "Rating", "copyFrom": "rating" } },
              { "op": "delete", "type": "field", "target": "accounts.rating" } ]
            """, ct);

        var created = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/environments", app.Owner, app.Tenant,
            body: new { name = "development" }), ct);
        created.StatusCode.Should().Be(System.Net.HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
        JsonElement job = default;
        for (var i = 0; i < 200; i++)
        {
            var jobs = await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/jobs?pageSize=20", app.Owner, app.Tenant), ct))
                .Content.ReadFromJsonAsync<JsonElement>(ct);
            job = jobs.GetProperty("items").EnumerateArray().FirstOrDefault(j => j.GetProperty("kind").GetString() == "environments.copy");
            if (job.ValueKind == JsonValueKind.Object && job.GetProperty("status").GetString() is "Succeeded" or "Failed") break;
            await Task.Delay(100, ct);
        }
        job.GetProperty("status").GetString().Should().Be("Succeeded", job.ToString());
        var published = await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/plugins/crm/_model/published", app.Owner,
            $"{app.Tenant}/development"), ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        published.GetProperty("config").GetProperty("tables")[0].GetProperty("fields").EnumerateArray()
            .Select(f => f.GetProperty("apiName").GetString()).Should().Contain("account_rating").And.NotContain("rating");
    }
}
