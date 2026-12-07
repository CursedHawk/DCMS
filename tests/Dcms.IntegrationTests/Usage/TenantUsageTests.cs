extern alias JobsWorkerApp;
extern alias AdminApiApp;
extern alias PlatformApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Tenancy.Usage;
using Dcms.AdminApi.Tenancy.Usage;
using JobsWorkerApp::Dcms.AdminApi.Tenancy.Usage;
using PlatformApiApp::Dcms.PlatformApi.Reporting;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.Shared.Data.Rls;

namespace Dcms.IntegrationTests.Usage;

/// <summary>
/// The usage snapshot: every category measured for the asking tenant and nobody else, the
/// Recalculate rate limit, and who may read what.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class TenantUsageTests(ContentFlowFixture fixture)
{
    private const string Model = """
        [ { "op": "create", "type": "table", "value": { "apiName": "companies", "displayName": "Company", "primaryFieldId": "name",
              "fields": [ { "apiName": "name", "displayName": "Name", "required": true } ] } } ]
        """;

    private static readonly Guid SuperAdmin = Guid.NewGuid();

    [DockerFact]
    public async Task A_tenant_is_measured_by_category_and_never_counts_another_tenants_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var mine = await TenantWithRecordsAsync(3, ct);
        await TenantWithRecordsAsync(5, ct);

        var res = await mine.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/usage/recalculate", mine.Owner, mine.Tenant), ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(ct));
        var usage = await res.Content.ReadFromJsonAsync<JsonElement>(ct);

        var categories = usage.GetProperty("categories").EnumerateArray().ToList();
        var keys = categories.Select(c => c.GetProperty("key").GetString()).ToList();
        keys.Should().Contain(["dynamicApps", "plugins", "workspace"]);
        usage.GetProperty("totalBytes").GetInt64().Should().Be(categories.Sum(c => c.GetProperty("bytes").GetInt64()));
        usage.GetProperty("quotaBytes").GetInt64().Should().Be(5L * 1024 * 1024 * 1024);

        // Exactly this tenant's three records; the other tenant's five do not leak in.
        var records = Item(categories, "dynamicApps", "records");
        records.GetProperty("rows").GetInt64().Should().Be(3);
        records.GetProperty("kind").GetString().Should().Be("database");
        Item(categories, "plugins", "plugin:dynamic-apps").GetProperty("label").GetString().Should().NotBe("plugin:dynamic-apps");

        // Sorted biggest first, at both levels.
        categories.Select(c => c.GetProperty("bytes").GetInt64()).Should().BeInDescendingOrder();

        // A second click straight away is refused; the snapshot stays readable.
        var again = await mine.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/usage/recalculate", mine.Owner, mine.Tenant), ct);
        again.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        again.Headers.RetryAfter.Should().NotBeNull();

        // The console's tenant page reads the same snapshot through obs.v_tenant_usage.
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = PlatformOverviewEndpoints.TenantSelect + "\nWHERE i.tenant_slug = @slug";
            cmd.Parameters.AddWithValue("slug", mine.Tenant);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            (await reader.ReadAsync(ct)).Should().BeTrue();
            // The console's own reader, so a column it reads that the SELECT lacks fails here.
            PlatformOverviewEndpoints.ReadTenant(reader).Slug.Should().Be(mine.Tenant);
            reader.GetInt64(reader.GetOrdinal("usage_bytes")).Should().Be(usage.GetProperty("totalBytes").GetInt64());
            JsonDocument.Parse(reader.GetString(reader.GetOrdinal("categories"))).RootElement.GetArrayLength()
                .Should().Be(categories.Count);
        }

        var read = await mine.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/usage", mine.Owner, mine.Tenant), ct);
        (await read.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("measuredAt").GetDateTimeOffset()
            .Should().Be(usage.GetProperty("measuredAt").GetDateTimeOffset());
    }

    [DockerFact]
    public async Task Usage_needs_tenant_settings_and_the_tenant_routes_need_the_console()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        var tenantId = await TenantIdAsync(app.Tenant, ct);

        var editor = await app.AddMemberAsync(["content:read"], ct);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/usage", editor, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/usage/recalculate", editor, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Before the first measurement there is nothing to show, and that is not an error.
        var before = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/usage", app.Owner, app.Tenant), ct);
        (await before.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("measuredAt").ValueKind.Should().Be(JsonValueKind.Null);

        // The tenant's own owner is not the console.
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/tenants/{tenantId}/usage/recalculate", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/directory", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var measured = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/tenants/{tenantId}/usage/recalculate", SuperAdmin, "", "SuperAdmin"), ct);
        measured.StatusCode.Should().Be(HttpStatusCode.OK, await measured.Content.ReadAsStringAsync(ct));

        var directory = await (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/directory", SuperAdmin, "", "SuperAdmin"), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        directory.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("email").GetString())
            .Should().Contain($"{app.Owner:N}@dcms.test");
        directory.GetProperty("plugins").EnumerateArray().Select(p => p.GetProperty("slug").GetString()).Should().Contain("crm");

        // The console's environment switch: every environment with what it holds; production's id is the tenant's.
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/environments", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var environments = await (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/environments", SuperAdmin, "", "SuperAdmin"), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        var production = environments.EnumerateArray().Single(e => e.GetProperty("isProduction").GetBoolean());
        production.GetProperty("id").GetGuid().Should().Be(tenantId);
        production.GetProperty("apps").GetInt32().Should().BeGreaterThan(0, "crm is installed there");
        (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/directory?environment={Guid.NewGuid()}", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "an environment of no such tenant");

        // Domains: a provided address, made and verified for the tenant, that serves nothing until linked.
        var provisioned = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/domains/provisioned", app.Owner, app.Tenant), ct);
        provisioned.EnsureSuccessStatusCode();
        var domainId = (await provisioned.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/domains", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var listed = await (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/domains", SuperAdmin, "", "SuperAdmin"), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        var domain = listed.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == domainId);
        domain.GetProperty("kind").GetString().Should().Be("provided");
        domain.GetProperty("environment").GetProperty("name").GetString().Should().Be("production");
        domain.GetProperty("notServing").GetString().Should().Be("unlinked");
        domain.GetProperty("txt").ValueKind.Should().Be(JsonValueKind.Null, "a provided address is verified when it is made");
        domain.GetProperty("certificate").GetProperty("state").GetString().Should().Be("none", "no certificate here covers it");
        (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Post, $"/api/admin/tenants/{Guid.NewGuid()}/domains/{domainId}/certificate/reissue", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "the domain is another tenant's");
        (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{Guid.NewGuid()}/domains", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound, "no such tenant");
        (await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{tenantId}/domains?environment={tenantId}", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        // A verified domain with no certificate yet: the console asks the edge for one.
        var reissued = await app.Admin.SendAsync(
            AppHarness.Req(HttpMethod.Post, $"/api/admin/tenants/{tenantId}/domains/{domainId}/certificate/reissue", SuperAdmin, "", "SuperAdmin"), ct);
        reissued.StatusCode.Should().Be(HttpStatusCode.Accepted, await reissued.Content.ReadAsStringAsync(ct));

        // Features (ADR 0043): what the workspace may use, each with the platform default and its choices.
        var featuresUrl = $"/api/admin/tenants/{tenantId}/features";
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, featuresUrl, app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/tenants/{Guid.NewGuid()}/features", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, featuresUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, object> { ["domains.custom"] = "yes" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, featuresUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, object> { ["domains.custom"] = false } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK, "it says how many apps switched");
        var features = (await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, featuresUrl, SuperAdmin, "", "SuperAdmin"), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().ToList();
        var custom = features.Single(f => f.GetProperty("key").GetString() == "domains.custom");
        custom.GetProperty("kind").GetString().Should().Be("bool");
        custom.GetProperty("value").GetBoolean().Should().BeFalse();
        var denied = features.Single(f => f.GetProperty("key").GetString() == "plugins.denied");
        denied.GetProperty("kind").GetString().Should().Be("list");
        denied.GetProperty("choices").GetArrayLength().Should().BeGreaterThan(0, "every installed plugin can be denied");
        denied.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null, "not set here: the platform default");
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, featuresUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, object>() }), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Limits (ADR 0042): defaults until an override; the console replaces the overrides whole.
        var limitsUrl = $"/api/admin/tenants/{tenantId}/limits";
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, limitsUrl, app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        async Task<JsonElement> Limit(string key) =>
            (await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, limitsUrl, SuperAdmin, "", "SuperAdmin"), ct))
                .Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().Single(l => l.GetProperty("key").GetString() == key);
        var environmentsLimit = await Limit("workspace.environments");
        environmentsLimit.GetProperty("default").GetInt64().Should().Be(10);
        environmentsLimit.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        environmentsLimit.GetProperty("used").GetInt64().Should().Be(1);

        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, limitsUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, long?> { ["workspace.environments"] = 0 } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, limitsUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, long?> { ["workspace.environments"] = 3 } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Limit("workspace.environments")).GetProperty("value").GetInt64().Should().Be(3);

        // Enforced: with production alone allowed, the workspace cannot add another environment.
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, limitsUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, long?> { ["workspace.environments"] = 1 } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var refused = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/environments", app.Owner, app.Tenant,
            body: new { name = "over-limit", empty = true }), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("Ask the platform");
        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Put, limitsUrl, SuperAdmin, "", "SuperAdmin",
            new { overrides = new Dictionary<string, long?>() }), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/tenants/{Guid.NewGuid()}/usage/recalculate", SuperAdmin, "", "SuperAdmin"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<AppHarness> TenantWithRecordsAsync(int count, CancellationToken ct)
    {
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.PublishAsync(Model, ct);
        for (var i = 0; i < count; i++)
        {
            await app.JsonAsync(HttpMethod.Post, "/_records/companies", ct, new { name = $"Company {i}" }, HttpStatusCode.Created);
        }
        return app;
    }

    private async Task<Guid> TenantIdAsync(string slug, CancellationToken ct)
    {
        await using var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT "Id"::uuid FROM tenancy.tenants WHERE "Identifier" = @slug""";
        cmd.Parameters.AddWithValue("slug", slug);
        return (Guid)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static JsonElement Item(List<JsonElement> categories, string category, string key) =>
        categories.Single(c => c.GetProperty("key").GetString() == category)
            .GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == key);
}

/// <summary>No Docker: the map is checked against the RLS table list at build time.</summary>
public sealed class TenantUsageMapTests
{
    [Fact]
    public void Every_tenant_table_has_a_category_and_no_mapping_is_stale()
    {
        TenantUsageMap.Tables.Keys.Should().BeEquivalentTo(RlsConfigurator.TenantTables);
    }

    [Fact]
    public void Every_category_is_one_the_consoles_know()
    {
        TenantUsageMap.Tables.Values.Select(t => t.Category).Distinct()
            .Should().BeSubsetOf(["media", "sites", "plugins", "dynamicApps", "ai", "audit", "workspace"]);
    }
}
