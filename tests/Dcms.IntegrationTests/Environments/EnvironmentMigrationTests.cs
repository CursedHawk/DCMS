extern alias JobsWorkerApp;
extern alias AdminApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Environments;
using JobsWorkerApp::Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.UserAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Environments;

/// <summary>
/// Configuration moves between environments as migrations (ADR 0026, on ADR 0028's dimension): cut from what changed since
/// the baseline, every change reviewed against the receiving environment before it is applied, a
/// conflict resolved by the reviewer, the last one rolled back. The jobs that apply them are run
/// here by calling the engine they call, since the fixture keeps job lanes off.
/// </summary>
[Collection(AdminApiCollection.Name)]
public class EnvironmentMigrationTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    /// <summary>The fixture's admin-api with git on: deployments run in git only (ADR 0044 GC2.6).</summary>
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AdminApiApp::Program> _host = null!;

    public async ValueTask InitializeAsync() => _host = await TestGit.HostAsync(fixture.Factory);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string? tenantSlug = null, object? body = null, string roles = "")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (tenantSlug is not null) EnvironmentTarget.Apply(req, tenantSlug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage res, CancellationToken ct)
    {
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
        return await res.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private sealed record Workspace(string Prod, string Dev, Guid ProdId, Guid DevId, Guid Owner)
    {
        public TenantEnvironment ProdEnv { get; init; } = null!;
        public TenantEnvironment DevEnv { get; init; } = null!;
    }

    private async Task<Workspace> WorkspaceAsync(HttpClient client, CancellationToken ct)
    {
        var slug = "envmig-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var created = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct);
        // As the job its creation queues: the workspace moves into git before anything else.
        await TestGit.ConvertAsync(_host.Services, created.GetProperty("tenantId").GetGuid(), ct);
        var dev = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct);
        var (prodId, devId) = (created.GetProperty("tenantId").GetGuid(), dev.GetProperty("id").GetGuid());
        var ws = new Workspace(slug, $"{slug}/development", prodId, devId, owner)
        {
            ProdEnv = await EnvironmentTarget.LoadAsync(_host.Services, prodId, prodId),
            DevEnv = await EnvironmentTarget.LoadAsync(_host.Services, prodId, devId),
        };
        // The copy job, as jobs-worker would run it.
        await Engine(m => m.CopyAsync(ws.DevEnv, ws.ProdEnv, ct));
        await EnvironmentTarget.OpenAsync(_host.Services, slug);
        return ws;
    }

    private async Task Engine(Func<EnvironmentMigrator, Task> act)
    {
        using var scope = _host.Services.CreateScope();
        await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
    }

    private static Task<HttpResponseMessage> Role(HttpClient client, Guid owner, string tenant, string name, string[] permissions) =>
        client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, tenant, new { name, permissions }));

    private static async Task<string[]> RolePermissionsAsync(HttpClient client, Guid owner, string tenant, string name, CancellationToken ct)
    {
        var roles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", owner, tenant), ct), ct);
        return roles.EnumerateArray().Where(r => r.GetProperty("name").GetString() == name)
            .SelectMany(r => r.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!))
            .Order().ToArray();
    }

    private static async Task<Guid> CutAsync(HttpClient client, Workspace ws, string name, CancellationToken ct)
    {
        var migration = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev, new { name }), ct), ct);
        return migration.GetProperty("migrationId").GetGuid();
    }

    private static async Task<List<JsonElement>> PendingAsync(HttpClient client, Workspace ws, CancellationToken ct) =>
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}", ws.Owner, ws.Prod), ct), ct))
        .EnumerateArray().ToList();

    [DockerFact]
    public async Task A_migration_takes_only_the_changes_chosen_and_leaves_the_rest_unpublished()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        (await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Role(client, ws.Owner, ws.Dev, "Reviewers", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created);

        var migration = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev,
            new { name = "Editors only", changes = new[] { "roles/Editors" } }), ct), ct);
        migration.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Editors");

        var left = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct);
        left.EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Reviewers");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev,
            new { name = "Nothing", changes = new[] { "roles/Editors" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "that one is cut already");
    }

    /// <summary>
    /// hr-system, 2026-12-07: "Roll back" on the migration development had just cut undid
    /// development's own work. Where a migration was cut it is withdrawn instead, changing nothing
    /// there, and only until another environment has deployed it.
    /// </summary>
    [DockerFact]
    public async Task A_migration_is_withdrawn_where_it_was_cut_never_rolled_back_there()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        (await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created);
        var cut = await CutAsync(client, ws, "Editors", ct);

        var rollback = await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/migrations/{cut}/rollback", ws.Owner, ws.Dev), ct);
        rollback.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await rollback.Content.ReadAsStringAsync(ct)).Should().Contain("rollbackCutHere");

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/migrations/{cut}/withdraw", ws.Owner, ws.Dev), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK, "the withdraw job ran");
        (await RolePermissionsAsync(client, ws.Owner, ws.Dev, "Editors", ct)).Should().Equal(["content:read"], "withdrawing changes nothing here");
        var changes = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct);
        changes.EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Editors");
        (await PendingAsync(client, ws, ct)).Should().BeEmpty("nothing is offered to production any more");

        // Once deployed elsewhere it is that environment's history too, and stays.
        var again = await CutAsync(client, ws, "Editors again", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, again, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        var refused = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/migrations/{again}/withdraw", ws.Owner, ws.Dev), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("withdrawDeployed");
    }

    [DockerFact]
    public async Task A_change_in_development_is_cut_reviewed_and_applied_in_production()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);

        // A copied environment starts with nothing unpublished.
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct))
            .EnumerateArray().Should().BeEmpty();

        (await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read", "content:write"])).StatusCode.Should().Be(HttpStatusCode.Created);
        var changes = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct);
        changes.EnumerateArray().Select(c => (c.GetProperty("id").GetString(), c.GetProperty("op").GetString()))
            .Should().Equal(("roles/Editors", "add"));

        var migration = await CutAsync(client, ws, "Add editors", ct);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev, new { name = "Again" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "nothing changed since");

        // Production reviews it before anything happens.
        var pending = await PendingAsync(client, ws, ct);
        pending.Should().ContainSingle();
        var change = pending[0].GetProperty("changes")[0];
        change.GetProperty("outcome").GetString().Should().Be("apply");
        change.GetProperty("after").GetProperty("Permissions").EnumerateArray().Should().HaveCount(2);
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().BeEmpty("reviewing applies nothing");

        // Applying is a job; the request only queues it.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/pending/apply", ws.Owner, ws.Prod,
            new { from = ws.DevId, upTo = migration }), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().Equal("content:read", "content:write");
        (await PendingAsync(client, ws, ct)).Should().BeEmpty();
        var history = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/migrations", ws.Owner, ws.Prod), ct), ct);
        history[0].GetProperty("name").GetString().Should().Be("Add editors");
        history[0].GetProperty("originName").GetString().Should().Be("development");
        // Production's baseline moved with it: the applied change is not its own to cut again.
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty();
    }

    [DockerFact]
    public async Task Changes_merge_into_what_production_edited_and_a_real_conflict_waits_for_the_reviewer()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"]);
        var first = await CutAsync(client, ws, "Add editors", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, first, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        // Both sides change the role: development adds publishing, production swaps reading
        // content for reading media by hand. Permissions are a set, so the two merge.
        var devRoles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, ws.Dev), ct), ct);
        var devEditors = devRoles.EnumerateArray().First(r => r.GetProperty("name").GetString() == "Editors").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{devEditors}", ws.Owner, ws.Dev,
            new { name = "Editors", permissions = new[] { "content:read", "content:publish" } }), ct)).IsSuccessStatusCode.Should().BeTrue();
        var second = await CutAsync(client, ws, "Editors publish", ct);
        var prodRoles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, ws.Prod), ct), ct);
        var prodEditors = prodRoles.EnumerateArray().First(r => r.GetProperty("name").GetString() == "Editors").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{prodEditors}", ws.Owner, ws.Prod,
            new { name = "Editors", permissions = new[] { "media:read" } }), ct)).IsSuccessStatusCode.Should().BeTrue();

        var pending = await PendingAsync(client, ws, ct);
        pending[0].GetProperty("changes")[0].GetProperty("outcome").GetString().Should().Be("merge");
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().BeEquivalentTo(["content:publish", "media:read"],
            "development's addition lands, and production's own edit stays");

        // Only the last one rolls back, and it takes out only what the migration put in.
        var older = () => Engine(m => m.RollbackAsync(ws.ProdEnv, first, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await older.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.rollbackNotLast");
        await Engine(m => m.RollbackAsync(ws.ProdEnv, second, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().Equal("media:read");
        (await PendingAsync(client, ws, ct)).Should().ContainSingle("a rolled-back migration is pending again");

        // Development deletes the role production changed: that is the whole item, the reviewer's call.
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/roles/{devEditors}", ws.Owner, ws.Dev), ct)).IsSuccessStatusCode.Should().BeTrue();
        var third = await CutAsync(client, ws, "Drop editors", ct);
        pending = await PendingAsync(client, ws, ct);
        pending[1].GetProperty("changes")[0].GetProperty("outcome").GetString().Should().Be("conflict");
        var unresolved = () => Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, third, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await unresolved.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.conflictUnresolved");
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, third,
            new Dictionary<string, string> { [$"{third}/roles/Editors"] = "skip" }, new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().BeEquivalentTo(["content:publish", "media:read"],
            "the second migration merged again on the way, and the skipped delete left the role");
    }

    /// <summary>
    /// ADR 0044 GC0.3: a role renamed in development was deployed as one role removed and another
    /// added, so production's role went, and everyone holding it lost it. A rename is one change
    /// now: production's role takes the new name and stays the same role, its members with it.
    /// </summary>
    [DockerFact]
    public async Task A_renamed_role_deploys_as_the_same_role_and_rolls_back_to_its_old_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        (await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created);
        await Engine(async m => await m.ApplyAsync(ws.ProdEnv, ws.DevEnv, await CutAsync(client, ws, "Editors", ct),
            new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        async Task<Guid?> RoleId(string tenant, string name) =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, tenant), ct), ct)).EnumerateArray()
            .Where(r => r.GetProperty("name").GetString() == name).Select(r => (Guid?)r.GetProperty("id").GetGuid()).FirstOrDefault();
        var prodEditors = await RoleId(ws.Prod, "Editors");

        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{await RoleId(ws.Dev, "Editors")}", ws.Owner, ws.Dev,
            new { name = "Writers", permissions = new[] { "content:read", "content:write" } }), ct)).IsSuccessStatusCode.Should().BeTrue();
        var changes = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct);
        changes.EnumerateArray().Select(c => (c.GetProperty("id").GetString(), c.GetProperty("previousKey").GetString()))
            .Should().Equal([("roles/Writers", "Editors")], "one change, not Editors removed and Writers added");

        var rename = await CutAsync(client, ws, "Editors are writers", ct);
        (await PendingAsync(client, ws, ct))[0].GetProperty("changes")[0].GetProperty("outcome").GetString().Should().Be("apply");
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, rename, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        (await RoleId(ws.Prod, "Writers")).Should().Be(prodEditors, "the same role, so whoever held it still does");
        (await RoleId(ws.Prod, "Editors")).Should().BeNull();
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Writers", ct)).Should().Equal("content:read", "content:write");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty("production's baseline took the rename");

        await Engine(m => m.RollbackAsync(ws.ProdEnv, rename, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await RoleId(ws.Prod, "Editors")).Should().Be(prodEditors, "rolled back by renaming back");
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().Equal("content:read");
        (await RoleId(ws.Prod, "Writers")).Should().BeNull();
    }

    /// <summary>
    /// ADR 0044 GC0.4: a setting bound to a variable deploys as its expression, and each
    /// environment resolves it with its own value; a secret reaches the kind's own store and is
    /// never part of what deploys.
    /// </summary>
    [DockerFact]
    public async Task A_variable_deploys_as_its_expression_and_each_environment_resolves_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        async Task Ok(HttpRequestMessage req) => (await client.SendAsync(req, ct)).IsSuccessStatusCode.Should().BeTrue(req.RequestUri!.ToString());
        await Ok(Req(HttpMethod.Put, $"/api/admin/environments/{ws.DevId}/variables/API_HOST", ws.Owner, ws.Dev, new { value = "dev.api.invalid", secret = false }));
        await Ok(Req(HttpMethod.Put, $"/api/admin/environments/{ws.DevId}/variables/API_KEY", ws.Owner, ws.Dev, new { value = "dev-key", secret = true }));
        await Ok(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/variables/API_HOST", ws.Owner, ws.Prod, new { value = "prod.api.invalid", secret = false }));
        await Ok(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/variables/API_KEY", ws.Owner, ws.Prod, new { value = "prod-key", secret = true }));
        await Ok(Req(HttpMethod.Put, "/api/admin/connections/tickets", ws.Owner, ws.Dev, new
        {
            name = "Tickets", baseUrl = "https://dev.api.invalid/v1", authKind = "header", authName = "X-Api-Key",
            secret = "typed-by-hand", operations = new[] { "/events" }, refreshMinutes = 30,
        }));
        await Ok(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/bindings", ws.Owner, ws.Dev,
            new { kind = "api-connections", key = "tickets", path = "/BaseUrl", expression = "https://${{ vars.API_HOST }}/v1" }));
        await Ok(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/bindings", ws.Owner, ws.Dev,
            new { kind = "api-connections", key = "tickets", path = "$secrets/key", expression = "${{ secrets.API_KEY }}" }));

        var listed = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/{ws.DevId}/variables", ws.Owner, ws.Dev), ct), ct);
        listed.GetRawText().Should().NotContain("dev-key", "a secret is never read back");
        var change = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct))
            .EnumerateArray().Single(c => c.GetProperty("id").GetString() == "api-connections/tickets");
        change.GetRawText().Should().Contain("${{ vars.API_HOST }}").And.Contain("${{ secrets.API_KEY }}")
            .And.NotContain("dev.api.invalid").And.NotContain("dev-key").And.NotContain("typed-by-hand");

        var migration = await CutAsync(client, ws, "Tickets", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        using var scope = _host.Services.CreateScope();
        var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        ApiConnection Row(Guid environmentId)
        {
            using var rls = RlsScope.Environment(ws.ProdId, environmentId);
            return cms.ApiConnections.IgnoreTenantFilter().AsNoTracking().Single(c => c.EnvironmentId == environmentId && c.Slug == "tickets");
        }
        var prod = Row(ws.ProdId);
        prod.BaseUrl.Should().Be("https://prod.api.invalid/v1", "production resolves the variable with its own value");
        Dcms.IntegrationTests.Social.FakeTransitEncryptor.Reveal(prod.SecretCiphertext!).Should().Be("prod-key");
        Dcms.IntegrationTests.Social.FakeTransitEncryptor.Reveal(Row(ws.DevId).SecretCiphertext!).Should().Be("dev-key",
            "binding the secret applied development's own value");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty("production exports the expression it received, not its resolved value");

        // A variable configuration uses is never deleted from under it.
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/environments/{ws.ProdId}/variables/API_HOST", ws.Owner, ws.Prod), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        // Changing it re-applies what uses it.
        await Ok(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/variables/API_HOST", ws.Owner, ws.Prod, new { value = "new.api.invalid", secret = false }));
        Row(ws.ProdId).BaseUrl.Should().Be("https://new.api.invalid/v1");
    }

    /// <summary>
    /// ADR 0044 GC0.5: what deploys — and will be files in git — holds no secret, no ciphertext and
    /// no row id of the environment it came from, for every kind registered.
    /// </summary>
    [DockerFact]
    public async Task Configuration_carries_no_secret_ciphertext_or_row_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        async Task<JsonElement> Send(HttpMethod method, string url, object? body = null)
        {
            var res = await client.SendAsync(Req(method, url, ws.Owner, ws.Dev, body), ct);
            res.IsSuccessStatusCode.Should().BeTrue(url);
            return res.StatusCode == HttpStatusCode.NoContent ? default : await JsonAsync(res, ct);
        }
        var site = (await Send(HttpMethod.Post, "/api/admin/sites", new { name = "Leaky", renderMode = "StaticPrerender" })).GetProperty("id").GetString()!;
        var plugin = (await Send(HttpMethod.Post, "/api/admin/plugins/instances",
            new { pluginId = "blog", slug = "leaky", name = "Leaky", config = "{}" })).GetProperty("id").GetString()!;
        await Send(HttpMethod.Put, "/api/admin/connections/leaky", new
        {
            name = "Leaky", baseUrl = "https://leaky.api.invalid", authKind = "header", authName = "X-Key",
            secret = "leak-typed-key", operations = new[] { "/x" }, refreshMinutes = 30,
        });
        await Send(HttpMethod.Put, $"/api/admin/environments/{ws.DevId}/variables/LEAK", new { value = "leak-env-secret", secret = true });
        await Send(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/bindings",
            new { kind = "api-connections", key = "leaky", path = "$secrets/key", expression = "${{ secrets.LEAK }}" });
        (await Role(client, ws.Owner, ws.Dev, "Leakers", ["content:read"])).IsSuccessStatusCode.Should().BeTrue();

        var items = await Send(HttpMethod.Get, $"/api/admin/environments/{ws.DevId}/items");
        var values = string.Join("\n", items.EnumerateArray().Select(i => i.GetProperty("value").GetRawText()));
        var changes = (await Send(HttpMethod.Get, "/api/admin/environments/changes")).GetRawText();
        items.EnumerateArray().Select(i => i.GetProperty("kind").GetString()).Should().Contain(["sites", "plugins", "api-connections", "roles"]);
        foreach (var text in new[] { values, changes })
        {
            text.Should().NotContain("leak-").And.NotContain("vault:").And.NotContain(Dcms.IntegrationTests.Social.FakeTransitEncryptor.Prefix);
        }
        values.Should().NotContain(site).And.NotContain(plugin, "a value names other items by their keys, never this environment's rows");
    }

    [DockerFact]
    public async Task Deployments_come_only_from_a_source_the_environment_lists()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);

        // Production does not deploy into development: development lists no sources.
        (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.ProdId}", ws.Owner, ws.Dev), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // Nor does a tenant outside the workspace.
        (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={Guid.NewGuid()}", ws.Owner, ws.Prod), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [DockerFact]
    public async Task Plugin_instances_and_their_settings_move_with_a_migration()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var migration = await CutAsync(client, ws, "News blog", ct);

        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        var instances = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", ws.Owner, ws.Prod), ct), ct);
        instances.EnumerateArray().Select(i => i.GetProperty("slug").GetString()).Should().Contain("news");
    }

    [DockerFact]
    public async Task Published_content_deploys_when_chosen_with_its_references_resolved_here()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        // Content is in git only where the workspace says so (ADR 0044 GC5.1).
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/content", ws.Owner, ws.Prod, new { patterns = "news/post" }), ct))
            .EnsureSuccessStatusCode();
        var news = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct), ct)).GetProperty("id").GetGuid();
        async Task<Guid> PublishAsync(string slug, object data)
        {
            var id = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/content", ws.Owner, ws.Dev,
                new { pluginInstanceId = news, contentType = "post", slug, data }), ct), ct)).GetProperty("id").GetGuid();
            await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{id}/publish", ws.Owner, ws.Dev), ct), ct);
            return id;
        }
        var about = await PublishAsync("about", new { title = "About us", body = "<p>x</p>" });
        var file = new ByteArrayContent(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        var upload = Req(HttpMethod.Post, "/api/admin/media", ws.Owner, ws.Prod);
        upload.Content = new MultipartFormDataContent { { file, "file", "cover.png" } };
        var cover = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("id").GetGuid();
        await PublishAsync("hello", new { title = "Hello", body = "<p>x</p>", related = about.ToString(), coverImage = cover.ToString() });

        var changes = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct))
            .EnumerateArray().ToList();
        var hello = changes.Single(c => c.GetProperty("id").GetString() == "content/news/post/hello");
        hello.GetProperty("after").GetProperty("related").GetString().Should().Be("@content:news/post/about", "an id means nothing in another environment");
        hello.GetProperty("after").GetProperty("coverImage").GetString().Should().StartWith("@media:", "a media file is named by what it holds");

        var migration = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev,
            new { name = "News and posts", changes = new[] { "plugins/news", "content/news/post/hello", "content/news/post/about" } }), ct), ct))
            .GetProperty("migrationId").GetGuid();
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        var prodNews = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "news").GetProperty("id").GetGuid();
        async Task<Dictionary<string, (Guid Id, string Status)>> ProdPostsAsync() =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content?instanceId={prodNews}&contentType=post", ws.Owner, ws.Prod), ct), ct))
            .GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("slug").GetString()!, x => (x.GetProperty("id").GetGuid(), x.GetProperty("status").GetString()!));
        var prod = await ProdPostsAsync();
        prod.Keys.Should().BeEquivalentTo(["about", "hello"]);
        prod["hello"].Status.Should().Be("Published");
        var detail = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/{prod["hello"].Id}", ws.Owner, ws.Prod), ct), ct);
        detail.GetRawText().Should().Contain(prod["about"].Id.ToString(), "the reference is production's own about page")
            .And.NotContain(about.ToString())
            .And.Contain(cover.ToString(), "the workspace's library is shared: the same file");

        // A collection put in order by hand takes its order along; what only production has comes after.
        var extra = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/content", ws.Owner, ws.Prod,
            new { pluginInstanceId = prodNews, contentType = "post", slug = "local", data = new { title = "Local", body = "<p>x</p>" } }), ct), ct)).GetProperty("id").GetGuid();
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{extra}/publish", ws.Owner, ws.Prod), ct), ct);
        async Task DeployOrderAsync(string name)
        {
            var order = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev,
                new { name, changes = new[] { "content-order/news/post" } }), ct), ct)).GetProperty("migrationId").GetGuid();
            await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, order, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        }
        async Task<(bool Manual, string[] Slugs)> ProdOrderAsync()
        {
            var page = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/page?instanceId={prodNews}&contentType=post", ws.Owner, ws.Prod), ct), ct);
            return (page.GetProperty("manual").GetBoolean(), page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()!).ToArray());
        }
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/content/order", ws.Owner, ws.Dev, new { instanceId = news, contentType = "post", manual = true }), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/content/order/move", ws.Owner, ws.Dev,
            new { instanceId = news, contentType = "post", ids = new[] { about } }), ct)).EnsureSuccessStatusCode();
        (await ProdOrderAsync()).Manual.Should().BeFalse("development's order is development's until it is deployed");
        await DeployOrderAsync("Order posts");
        var ordered = await ProdOrderAsync();
        ordered.Manual.Should().BeTrue();
        ordered.Slugs.Should().Equal("hello", "about", "local");
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/content/order", ws.Owner, ws.Dev, new { instanceId = news, contentType = "post", manual = false }), ct)).EnsureSuccessStatusCode();
        await DeployOrderAsync("Newest first again");
        (await ProdOrderAsync()).Manual.Should().BeFalse();

        // Unpublished in development: unpublished in production with the next deployment, not deleted.
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{about}/unpublish", ws.Owner, ws.Dev), ct), ct);
        var second = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, ws.Dev,
            new { name = "Retire about", changes = new[] { "content/news/post/about" } }), ct), ct)).GetProperty("migrationId").GetGuid();
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await ProdPostsAsync())["about"].Status.Should().Be("Draft");
    }

    [DockerFact]
    public async Task A_feature_environment_merges_only_its_own_changes_and_goes_once_merged()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        // Work in development that production has not taken.
        await Role(client, ws.Owner, ws.Dev, "Unreleased", ["content:read"]);
        await CutAsync(client, ws, "Development work", ct);

        var feature = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "development-feature1", from = ws.DevId, feature = true, deleteWhenMerged = true }), ct), ct);
        var featureId = feature.GetProperty("id").GetGuid();
        feature.GetProperty("forkedFrom").GetGuid().Should().Be(ws.DevId);
        feature.GetProperty("purpose").GetString().Should().Be("feature");
        feature.GetProperty("mergesOwnChangesOnly").GetBoolean().Should().BeTrue("a feature merges only what it cut");
        var featureEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, featureId);
        await Engine(m => m.CopyAsync(featureEnv, ws.DevEnv, ct));
        await EnvironmentTarget.OpenAsync(_host.Services, ws.Prod);
        var featureTarget = $"{ws.Prod}/development-feature1";
        await Role(client, ws.Owner, featureTarget, "Feature", ["media:read"]);
        var featureCut = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, featureTarget,
            new { name = "Feature 1" }), ct), ct)).GetProperty("migrationId").GetGuid();

        // Development moves on; the feature takes what it did since the branch, and only that.
        feature.GetProperty("promotesFrom").EnumerateArray().Select(x => x.GetGuid()).Should().Equal([ws.DevId], "a feature takes from what it branched from");
        await Role(client, ws.Owner, ws.Dev, "Later", ["content:read"]);
        var later = await CutAsync(client, ws, "Development later", ct);
        var fromDev = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}", ws.Owner, featureTarget), ct), ct);
        fromDev.EnumerateArray().Select(p => p.GetProperty("migration").GetProperty("name").GetString()).Should().Equal(["Development later"]);
        using (var scope = _host.Services.CreateScope())
        {
            var job = ActivatorUtilities.CreateInstance<EnvironmentApplyJob>(scope.ServiceProvider, ActivatorUtilities.CreateInstance<PreviewEnvironments>(scope.ServiceProvider));
            using var rls = RlsScope.Environment(ws.ProdId, featureId);
            await job.RunAsync(new EnvironmentApplyPayload(ws.DevId, later, [], ws.Owner), new JobRun(ws.ProdId, featureId, ct));
        }
        (await RolePermissionsAsync(client, ws.Owner, featureTarget, "Later", ct)).Should().Equal("content:read");

        // Production takes deployments from the feature too.
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{ws.ProdId}", ws.Owner, ws.Prod,
            new { promotesFrom = new[] { ws.DevId, featureId } }), ct), ct);
        var pending = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={featureId}", ws.Owner, ws.Prod), ct), ct);
        pending.EnumerateArray().Select(p => p.GetProperty("migration").GetProperty("name").GetString())
            .Should().Equal(["Feature 1"], "development's unreleased work came with the branch, but is not the feature's to merge");

        // Merged into what it branched from (development), it goes.
        var devPending = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={featureId}", ws.Owner, ws.Dev), ct), ct);
        devPending.EnumerateArray().Should().ContainSingle();
        using (var scope = _host.Services.CreateScope())
        {
            var job = ActivatorUtilities.CreateInstance<EnvironmentApplyJob>(scope.ServiceProvider, ActivatorUtilities.CreateInstance<PreviewEnvironments>(scope.ServiceProvider));
            using var rls = RlsScope.Environment(ws.ProdId, ws.DevId);
            await job.RunAsync(new EnvironmentApplyPayload(featureId, featureCut, [], ws.Owner), new JobRun(ws.ProdId, ws.DevId, ct));
        }
        (await RolePermissionsAsync(client, ws.Owner, ws.Dev, "Feature", ct)).Should().Equal("media:read");
        var environments = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct);
        environments.GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString())
            .Should().NotContain("development-feature1", "merged, and set to go once it was");
    }

    [DockerFact]
    public async Task A_new_environment_stays_closed_until_its_copy_is_complete_and_shows_each_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await Role(client, ws.Owner, ws.Prod, "Editors", ["content:read"]);
        var qa = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "qa" }), ct), ct)).GetProperty("id").GetGuid();

        // Nothing opens it while the copy is being made: what changed there now, the copy would write over.
        var refused = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, $"{ws.Prod}/qa"), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().Should().Be("environment_setting_up");
        JsonElement Listed(JsonElement list) => list.GetProperty("environments").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == qa);
        Listed(await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct))
            .GetProperty("ready").GetBoolean().Should().BeFalse();

        // The copy job, as jobs-worker runs it, opens it when everything is in.
        using (var scope = _host.Services.CreateScope())
        {
            var job = ActivatorUtilities.CreateInstance<EnvironmentCopyJob>(scope.ServiceProvider);
            using var rls = RlsScope.Environment(ws.ProdId, qa);
            await job.RunAsync(new EnvironmentCopyPayload(ws.ProdId, []), new JobRun(ws.ProdId, qa, ct));
        }
        var listed = Listed(await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct));
        listed.GetProperty("ready").GetBoolean().Should().BeTrue();
        var steps = listed.GetProperty("setup").EnumerateArray().ToList();
        steps.Select(x => x.GetProperty("state").GetString()).Should().AllBe("done");
        steps.Single(x => x.GetProperty("key").GetString() == "kind:roles").GetProperty("done").GetInt32().Should().BeGreaterThan(0);
        (await RolePermissionsAsync(client, ws.Owner, $"{ws.Prod}/qa", "Editors", ct)).Should().Equal("content:read");
    }

    private sealed class JobRun(Guid tenantId, Guid environmentId, CancellationToken ct) : Dcms.Shared.Jobs.IJobContext
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public Guid? TenantId => tenantId;
        public Guid? EnvironmentId => environmentId;
        public Guid? ParentId => null;
        public int Attempt => 1;
        public CancellationToken Cancellation => ct;
        public ValueTask ReportAsync(long done, long? total = null, string? stageKey = null) => ValueTask.CompletedTask;
    }

    [DockerFact]
    public async Task A_link_to_a_service_environment_deploys_with_the_pipeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var billing = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "billing", service = true, empty = true }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, $"{ws.Prod}/billing",
            new { pluginId = "blog", slug = "invoices", name = "Invoices", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/links", ws.Owner, ws.Prod,
            new { kind = "contracts", targetEnvironmentId = billing, targetKey = "invoices", grants = new[] { "blog.posts/Get" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var changes = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Dev), ct), ct);
        changes.EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Contain("links/contracts/billing/invoices");
        var migration = await CutAsync(client, ws, "Use billing", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        var prodLinks = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/{ws.ProdId}/links", ws.Owner, ws.Prod), ct), ct);
        var link = prodLinks.EnumerateArray().Single();
        (link.GetProperty("kind").GetString(), link.GetProperty("targetEnvironmentId").GetGuid(), link.GetProperty("targetKey").GetString())
            .Should().Be(("contracts", billing, "invoices"));
        link.GetProperty("grants").EnumerateArray().Select(g => g.GetString()).Should().Equal("blog.posts/Get");
    }

    [DockerFact]
    public async Task A_deployment_cannot_grant_what_its_deployer_could_not()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);

        // Development widens Member, the role everyone holds, to members:manage.
        var devRoles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, ws.Dev), ct), ct);
        var member = devRoles.EnumerateArray().First(r => r.GetProperty("name").GetString() == "Member");
        var widened = member.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).Append("members:manage").ToArray();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{member.GetProperty("id").GetGuid()}", ws.Owner, ws.Dev,
            new { name = "Member", permissions = widened }), ct)).IsSuccessStatusCode.Should().BeTrue();
        var migration = await CutAsync(client, ws, "Members manage members", ct);

        // A deployer who may deploy and edit roles in production, and nothing else.
        var deployer = Guid.NewGuid();
        var role = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", ws.Owner, ws.Prod,
            new { name = "Deployer", permissions = new[] { "environments:promote", "roles:manage" } }), ct), ct);
        var invite = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", ws.Owner, ws.Prod,
            new { email = $"{deployer:N}@dcms.test", roleIds = new[] { role.GetProperty("id").GetString() } }), ct), ct);
        await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", deployer, body: new { token = invite.GetProperty("token").GetString() }), ct);

        var refused = () => Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(),
            new EnvironmentApplier(deployer, false), ct));
        var error = (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which;
        error.Key.Should().Be("environments.errors.notAllowed");
        error.Detail.Should().Be("members:manage");
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Member", ct)).Should().NotContain("members:manage");

        // The owner, who holds it, may.
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Member", ct)).Should().Contain("members:manage");
    }

    [DockerFact]
    public async Task A_skipped_change_is_not_counted_as_applied_when_a_later_change_is_authorised()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        async Task SetMember(string tenant, params string[] permissions)
        {
            var roles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, tenant), ct), ct);
            var id = roles.EnumerateArray().First(r => r.GetProperty("name").GetString() == "Member").GetProperty("id").GetGuid();
            (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{id}", ws.Owner, tenant,
                new { name = "Member", permissions }), ct)).IsSuccessStatusCode.Should().BeTrue();
        }

        // Production narrows Member by hand; development's changes merge into it.
        await SetMember(ws.Prod, "media:read");
        await SetMember(ws.Dev, "media:read", "analytics:read", "members:manage");
        var first = await CutAsync(client, ws, "Members manage members", ct);
        await SetMember(ws.Dev, "media:read", "analytics:read", "members:manage", "content:read");
        var second = await CutAsync(client, ws, "Members read content", ct);

        // A deployer who holds the second change's addition but not the first's.
        var deployer = Guid.NewGuid();
        var role = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", ws.Owner, ws.Prod,
            new { name = "Deployer", permissions = new[] { "environments:promote", "roles:manage", "content:read", "analytics:read" } }), ct), ct);
        var invite = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", ws.Owner, ws.Prod,
            new { email = $"{deployer:N}@dcms.test", roleIds = new[] { role.GetProperty("id").GetString() } }), ct), ct);
        await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", deployer, body: new { token = invite.GetProperty("token").GetString() }), ct);

        // Both: the first's members:manage is not the deployer's to give.
        var refused = () => Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second, new Dictionary<string, string>(), new EnvironmentApplier(deployer, false), ct));
        (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Detail.Should().Be("members:manage");
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Member", ct)).Should().Equal("media:read");

        // The first left out: the second merges in only what it adds, which the deployer holds.
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second, new Dictionary<string, string> { [$"{first}/roles/Member"] = "skip" },
            new EnvironmentApplier(deployer, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Member", ct)).Should().Equal("content:read", "media:read");
    }

    [DockerFact]
    public async Task A_change_left_out_in_one_environment_is_not_passed_on_from_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var feature = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "development-f", from = ws.DevId, feature = true }), ct), ct)).GetProperty("id").GetGuid();
        var featureEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, feature);
        await Engine(m => m.CopyAsync(featureEnv, ws.DevEnv, ct));
        await EnvironmentTarget.OpenAsync(_host.Services, ws.Prod);
        var inFeature = $"{ws.Prod}/development-f";
        await Role(client, ws.Owner, inFeature, "Kept", ["content:read"]);
        await Role(client, ws.Owner, inFeature, "Left out", ["media:read"]);
        var cut = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", ws.Owner, inFeature,
            new { name = "Feature" }), ct), ct)).GetProperty("migrationId").GetGuid();

        // Development merges the feature without one of its roles.
        await Engine(m => m.ApplyAsync(ws.DevEnv, featureEnv, cut, new Dictionary<string, string> { [$"{cut}/roles/Left out"] = "skip" },
            new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Dev, "Left out", ct)).Should().BeEmpty();

        // Production is offered from development what development has: not the role it left out.
        var pending = await PendingAsync(client, ws, ct);
        pending.Single().GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Kept");
    }

    [DockerFact]
    public async Task Api_connections_move_without_their_key_and_user_roles_move_by_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Environment(ws.ProdId, ws.DevId))
        {
            var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            cms.ApiConnections.Add(new ApiConnection
            {
                Id = Guid.NewGuid(), TenantId = ws.ProdId, Slug = "events", Name = "Events", BaseUrl = "https://api.example.test",
                AuthKind = "bearer", SecretCiphertext = "vault:v1:dev-only", Operations = ["/events"],
            });
            await cms.SaveChangesAsync(ct);
            var userAuth = scope.ServiceProvider.GetRequiredService<UserAuthDbContext>();
            userAuth.Roles.Add(new UserRole { Id = Guid.NewGuid(), TenantId = ws.ProdId, Key = "sales", Name = "Sales", Permissions = ["crm:read"] });
            await userAuth.SaveChangesAsync(ct);
        }
        var migration = await CutAsync(client, ws, "Events feed and sales role", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Tenant(ws.ProdId))
        {
            var connection = await scope.ServiceProvider.GetRequiredService<CmsDbContext>().ApiConnections.IgnoreTenantFilter()
                .SingleAsync(c => c.TenantId == ws.ProdId && c.Slug == "events", ct);
            connection.BaseUrl.Should().Be("https://api.example.test");
            connection.SecretCiphertext.Should().BeNull("a key is each environment's own");
            var role = await scope.ServiceProvider.GetRequiredService<UserAuthDbContext>().Roles.IgnoreTenantFilter()
                .SingleAsync(r => r.TenantId == ws.ProdId && r.Key == "sales", ct);
            role.Permissions.Should().Equal("crm:read");
        }

        // Production left to the pipeline still sets its own key, and only its key.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/policies", ws.Owner, ws.Prod,
            new[] { new { kind = "api-connections", itemKey = (string?)null, mode = "managed" } }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/connections/events", ws.Owner, ws.Prod, new
        {
            name = "Events", baseUrl = "https://elsewhere.example.test", authKind = "bearer", secret = "prod-key", operations = new[] { "/events" }, refreshMinutes = 60,
        }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/connections/events/secret", ws.Owner, ws.Prod, new { secret = "prod-key" }), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Tenant(ws.ProdId))
        {
            var connection = await scope.ServiceProvider.GetRequiredService<CmsDbContext>().ApiConnections.IgnoreTenantFilter()
                .SingleAsync(c => c.TenantId == ws.ProdId && c.Slug == "events", ct);
            connection.SecretCiphertext.Should().NotBeNull();
            connection.BaseUrl.Should().Be("https://api.example.test", "the rest stays the deployment's");
        }
    }

    [DockerFact]
    public async Task A_site_keeps_its_identity_across_environments()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var created = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", ws.Owner, ws.Dev,
            new { name = "Marketing", renderMode = "StaticPrerender" }), ct), ct);
        var devSite = created.GetProperty("id").GetGuid();
        var first = await CutAsync(client, ws, "Marketing site", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, first, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        async Task<List<(string Name, Guid Id)>> ProdSites() =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/sites", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Select(x => (x.GetProperty("name").GetString()!, x.GetProperty("id").GetGuid())).ToList();
        var prodSites = await ProdSites();
        prodSites.Select(x => x.Name).Should().Equal("Marketing");
        prodSites[0].Id.Should().NotBe(devSite, "each environment's rows have ids of their own");

        // A rename later finds the same site, not a second one.
        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Environment(ws.ProdId, ws.DevId))
        {
            var sites = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>();
            (await sites.Sites.IgnoreTenantFilter().SingleAsync(x => x.Id == devSite, ct)).Name = "Marketing 2026";
            await sites.SaveChangesAsync(ct);
        }
        var second = await CutAsync(client, ws, "Rename", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await ProdSites()).Should().Equal(("Marketing 2026", prodSites[0].Id));

        // What search engines may see (#648) is the site's too, and travels with it.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/sites/{devSite}/search", ws.Owner, ws.Dev,
            new { indexable = false, exclude = new[] { "/drafts/*" }, include = new[] { "/landing" } }), ct)).EnsureSuccessStatusCode();
        var third = await CutAsync(client, ws, "Search settings", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, third, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        var prodSearch = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{prodSites[0].Id}/search", ws.Owner, ws.Prod), ct), ct))
            .GetProperty("settings");
        prodSearch.GetProperty("indexable").GetBoolean().Should().BeFalse();
        prodSearch.GetProperty("exclude").EnumerateArray().Select(x => x.GetString()).Should().Equal("/drafts/*");
        prodSearch.GetProperty("include").EnumerateArray().Select(x => x.GetString()).Should().Equal("/landing");

        // Deleted, it is deleted there too: the deployment runs with no request, and the site's
        // lookup by the request's tenant found nothing, leaving it (hr-system, 2026-12-07).
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/sites/{devSite}", ws.Owner, ws.Dev), ct)).EnsureSuccessStatusCode();
        var fourth = await CutAsync(client, ws, "No more marketing", ct);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, fourth, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await ProdSites()).Should().BeEmpty();
    }

    [DockerFact]
    public async Task Configuration_left_to_deployments_is_refused_directly_and_local_items_are_skipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"]);
        await Role(client, ws.Owner, ws.Dev, "Reviewers", ["content:read"]);
        await Role(client, ws.Owner, ws.Prod, "Reviewers", ["media:read"]);

        // Production: roles come from the pipeline, except Reviewers, which is production's own.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/policies", ws.Owner, ws.Prod, new[]
        {
            new { kind = "roles", itemKey = (string?)null, mode = "managed" },
            new { kind = "roles", itemKey = (string?)"Reviewers", mode = "local" },
        }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var refused = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", ws.Owner, ws.Prod, new { name = "Ad hoc", permissions = new[] { "content:read" } }), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().Should().Be("environment_managed");
        (await Role(client, ws.Owner, ws.Dev, "Ad hoc", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created, "development is not locked");

        var migration = await CutAsync(client, ws, "Roles", ct);
        var pending = await PendingAsync(client, ws, ct);
        pending[0].GetProperty("changes").EnumerateArray()
            .ToDictionary(c => c.GetProperty("key").GetString()!, c => c.GetProperty("outcome").GetString())
            .Should().Contain("Reviewers", "local").And.Contain("Editors", "apply");

        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().Equal("content:read");
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Reviewers", ct)).Should().BeEquivalentTo(["media:read"], "production keeps its own");

        // Reviewers is production's own, so editing it there is still allowed.
        var prodRoles = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, ws.Prod), ct), ct);
        var reviewers = prodRoles.EnumerateArray().First(r => r.GetProperty("name").GetString() == "Reviewers").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{reviewers}", ws.Owner, ws.Prod,
            new { name = "Reviewers", permissions = new[] { "media:read", "analytics:read" } }), ct)).IsSuccessStatusCode.Should().BeTrue();
        // But not renamed onto a name the pipeline owns.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{reviewers}", ws.Owner, ws.Prod,
            new { name = "Editors 2", permissions = new[] { "media:read" } }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        // Nor by naming it twice, so the check reads one name and the handler binds the other.
        var twice = Req(HttpMethod.Put, $"/api/admin/roles/{reviewers}", ws.Owner, ws.Prod);
        twice.Content = new StringContent("""{"name":"Reviewers","Name":"Editors 2","permissions":["media:read"]}""",
            System.Text.Encoding.UTF8, "application/json");
        (await client.SendAsync(twice, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // Nor in an encoding the handler reads and the check does not.
        var encoded = Req(HttpMethod.Put, $"/api/admin/roles/{reviewers}", ws.Owner, ws.Prod);
        encoded.Content = new StringContent("{\"name\":\"Editors 2\",\"permissions\":[\"media:read\"]}", System.Text.Encoding.Unicode, "application/json");
        (await client.SendAsync(encoded, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // A new item under a name production keeps as its own may be made there.
        (await Role(client, ws.Owner, ws.Prod, "Auditors", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/policies", ws.Owner, ws.Prod, new[]
        {
            new { kind = "roles", itemKey = (string?)null, mode = "managed" },
            new { kind = "roles", itemKey = (string?)"Auditors", mode = "local" },
        }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Role(client, ws.Owner, ws.Prod, "Auditors", ["content:read"])).StatusCode.Should().Be(HttpStatusCode.Created);

        // Content too: a post is written, edited and published in production only when it is production's own.
        var news = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Prod,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/policies", ws.Owner, ws.Prod, new[]
        {
            new { kind = "content", itemKey = (string?)null, mode = "managed" },
            new { kind = "content", itemKey = (string?)"news/post/notice", mode = "local" },
        }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Task<HttpResponseMessage> Post(string slug) => client.SendAsync(Req(HttpMethod.Post, "/api/admin/content", ws.Owner, ws.Prod,
            new { pluginInstanceId = news, contentType = "post", slug, data = new { title = slug, body = "<p>x</p>" } }), ct);
        (await Post("hello")).StatusCode.Should().Be(HttpStatusCode.Conflict, "production's content comes from deployments");
        var order = await client.SendAsync(Req(HttpMethod.Put, "/api/admin/content/order", ws.Owner, ws.Prod, new { instanceId = news, contentType = "post", manual = true }), ct);
        order.StatusCode.Should().Be(HttpStatusCode.Conflict, "and so does its order");
        (await order.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString().Should().Be("environment_managed");
        var notice = (await JsonAsync(await Post("notice"), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{notice}/publish", ws.Owner, ws.Prod), ct))
            .IsSuccessStatusCode.Should().BeTrue("the notice is production's own");
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/policies", ws.Owner, ws.Prod, new[]
        {
            new { kind = "content", itemKey = (string?)null, mode = "managed" },
        }), ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/content/{notice}", ws.Owner, ws.Prod, new { data = new { title = "changed", body = "<p>x</p>" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "an item the pipeline owns is not edited directly");
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{notice}/unpublish", ws.Owner, ws.Prod), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [DockerFact]
    public async Task A_deployment_refused_on_a_conflict_is_asked_again_with_resolutions_and_after_a_rollback()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"]);
        var migration = await CutAsync(client, ws, "Editors", ct);

        async Task<Guid> ApplyAsync(object? resolutions = null) =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/pending/apply", ws.Owner, ws.Prod,
                new { from = ws.DevId, upTo = migration, resolutions }), ct), ct)).GetProperty("jobId").GetGuid();
        var first = await ApplyAsync();
        (await ApplyAsync()).Should().Be(first, "the same request twice is one deployment");

        // Failed, the same request again is a new deployment -- not the failed job handed back
        // while the console says "queued" (hr-system, 2026-12-07) -- and twice still one.
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """UPDATE jobs.jobs SET "Status" = 3 WHERE "Id" = @id""";
            cmd.Parameters.AddWithValue("id", first);
            (await cmd.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }
        var again = await ApplyAsync();
        again.Should().NotBe(first, "the failed deployment is asked again");
        (await ApplyAsync()).Should().Be(again);
        var resolved = await ApplyAsync(new Dictionary<string, string> { [$"{migration}/roles/Editors"] = "overwrite" });
        resolved.Should().NotBe(first, "a retry with resolutions is another");

        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        await Engine(m => m.RollbackAsync(ws.ProdEnv, migration, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await ApplyAsync()).Should().NotBe(first, "deploying again after a rollback is another deployment");
    }

    [DockerFact]
    public async Task The_reviewer_may_leave_any_change_out_and_a_later_deletion_needs_nothing_before_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"]);
        await Role(client, ws.Owner, ws.Dev, "Temps", ["content:read"]);
        var first = await CutAsync(client, ws, "Editors and temps", ct);
        var temps = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, ws.Dev), ct), ct))
            .EnumerateArray().Single(r => r.GetProperty("name").GetString() == "Temps").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/roles/{temps}", ws.Owner, ws.Dev), ct)).IsSuccessStatusCode.Should().BeTrue();
        var second = await CutAsync(client, ws, "No more temps", ct);

        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, second,
            new Dictionary<string, string> { [$"{first}/roles/Editors"] = "skip" }, new EnvironmentApplier(ws.Owner, false), ct));
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().BeEmpty("left out by the reviewer");
        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Temps", ct)).Should().BeEmpty("added and deleted within one deployment");
        var history = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/migrations", ws.Owner, ws.Prod), ct), ct);
        history.EnumerateArray().Single(m => m.GetProperty("name").GetString() == "Editors and temps")
            .GetProperty("resolutions").GetProperty("roles/Editors").GetString().Should().Be("skip");
    }

    [DockerFact]
    public async Task A_deployment_that_fails_partway_puts_back_everything_it_wrote()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var billing = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "billing", service = true, empty = true }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, $"{ws.Prod}/billing",
            new { pluginId = "blog", slug = "invoices", name = "Invoices", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        // The role and the app are written first (roles, apps, then links); the link then fails, its target gone.
        await Role(client, ws.Owner, ws.Dev, "Editors", ["content:read"]);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "notes", name = "Notes", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/links", ws.Owner, ws.Prod,
            new { kind = "contracts", targetEnvironmentId = billing, targetKey = "invoices", grants = new[] { "blog.posts/Get" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var migration = await CutAsync(client, ws, "Editors and billing", ct);
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/environments/{billing}", ws.Owner, ws.Prod), ct)).IsSuccessStatusCode.Should().BeTrue();

        var failed = () => Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await failed.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.undone");

        (await RolePermissionsAsync(client, ws.Owner, ws.Prod, "Editors", ct)).Should().BeEmpty("the role written before the failure is put back");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/migrations", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty("nothing of it is recorded");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty("nor left looking like production's own change");
        // An app is switched off, never deleted: what the undo left is no work of production's,
        // so asking again (hr-system, 2026-12-07) offers it plainly, not as a conflict.
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "notes").GetProperty("enabled").GetBoolean().Should().BeFalse();
        var pending = (await PendingAsync(client, ws, ct)).Should().ContainSingle("it is still waiting to deploy").Subject;
        pending.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("outcome").GetString()).Should().NotContain("conflict");
        pending.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "plugins/notes")
            .GetProperty("outcome").GetString().Should().Be("apply");
    }

    [DockerFact]
    public async Task An_app_of_its_own_and_an_app_link_never_share_an_address()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var billing = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "billing", service = true, empty = true }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, $"{ws.Prod}/billing",
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.ProdId}/links", ws.Owner, ws.Prod,
            new { kind = "app", targetEnvironmentId = billing, targetKey = "news", access = "read" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);

        // Production's /api/news is billing's: an app of its own there would never be reached.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Prod,
            new { pluginId = "blog", slug = "news", name = "Own news", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Nor does one arrive by deployment: refused, and nothing of it is left.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "news", name = "Own news", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var migration = await CutAsync(client, ws, "Own news", ct);
        var refused = () => Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, migration, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.undone");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Should().BeEmpty();

        // And the other way round: development has its own news, so it cannot link one.
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/links", ws.Owner, ws.Prod,
            new { kind = "app", targetEnvironmentId = billing, targetKey = "news", access = "read" }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [DockerFact]
    public async Task Deleting_a_stage_joins_the_stages_either_side_of_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var staging = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "staging", empty = true }), ct), ct)).GetProperty("id").GetGuid();
        // development -> staging -> production
        foreach (var (id, from) in new[] { (ws.ProdId, staging), (staging, ws.DevId) })
        {
            (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{id}", ws.Owner, ws.Prod, new { promotesFrom = new[] { from } }), ct))
                .IsSuccessStatusCode.Should().BeTrue();
        }
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{ws.DevId}", ws.Owner, ws.Prod, new { promotesFrom = Array.Empty<Guid>() }), ct))
            .IsSuccessStatusCode.Should().BeTrue();

        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/environments/{staging}", ws.Owner, ws.Prod), ct)).IsSuccessStatusCode.Should().BeTrue();
        var list = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct);
        list.GetProperty("environments").EnumerateArray().Single(e => e.GetProperty("name").GetString() == "production")
            .GetProperty("promotesFrom").EnumerateArray().Select(x => x.GetGuid()).Should().Equal(ws.DevId);
    }

    [DockerFact]
    public async Task An_environment_another_process_made_is_found_before_the_cache_lapses()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        using var scope = _host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<EnvironmentStore>();
        (await store.ListAsync(ws.ProdId, ct)).Should().HaveCount(2);

        // Made as the worker would see it: in the database, not in this process's cache.
        var made = new TenantEnvironment { Id = Guid.NewGuid(), TenantId = ws.ProdId, Name = "elsewhere", Order = -5 };
        await using (var db = new TenancyDbContext(new DbContextOptionsBuilder<TenancyDbContext>().UseNpgsql(fixture.PostgresConnectionString).Options))
        {
            db.Environments.Add(made);
            await db.SaveChangesAsync(ct);
        }
        (await store.GetAsync(ws.ProdId, made.Id, ct)).Should().NotBeNull();
        (await store.FindAsync(ws.ProdId, "elsewhere", ct)).Should().NotBeNull();
    }
}
