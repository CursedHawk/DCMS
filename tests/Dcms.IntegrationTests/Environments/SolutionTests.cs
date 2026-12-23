extern alias AdminApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Environments;

/// <summary>
/// Solutions (ADR 0045): each a repository of its own, owning its items in each environment it is
/// installed in, cut and deployed on its own; the environment itself is its main solution.
/// </summary>
[Collection(AdminApiCollection.Name)]
public class SolutionTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();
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

    private sealed record Workspace(string Prod, string Dev, Guid ProdId, Guid DevId, Guid Owner, TenantEnvironment ProdEnv, TenantEnvironment DevEnv);

    private async Task<Workspace> WorkspaceAsync(HttpClient client, CancellationToken ct)
    {
        var slug = "sol-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var created = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct);
        var prodId = created.GetProperty("tenantId").GetGuid();
        await TestGit.ConvertAsync(_host.Services, prodId, ct);
        var devId = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        var ws = new Workspace(slug, $"{slug}/development", prodId, devId, owner,
            await EnvironmentTarget.LoadAsync(_host.Services, prodId, prodId), await EnvironmentTarget.LoadAsync(_host.Services, prodId, devId));
        await Engine(m => m.CopyAsync(ws.DevEnv, ws.ProdEnv, ct));
        await EnvironmentTarget.OpenAsync(_host.Services, slug);
        return ws with { DevEnv = await EnvironmentTarget.LoadAsync(_host.Services, prodId, devId) };
    }

    private async Task<T> Engine<T>(Func<EnvironmentMigrator, Task<T>> act)
    {
        using var scope = _host.Services.CreateScope();
        return await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
    }

    private Task Engine(Func<EnvironmentMigrator, Task> act) => Engine(async m => { await act(m); return 0; });

    private static async Task RoleAsync(HttpClient client, Workspace ws, string tenant, string name, string[] permissions, CancellationToken ct) =>
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", ws.Owner, tenant, new { name, permissions }), ct))
        .StatusCode.Should().Be(HttpStatusCode.Created);

    private static async Task<string[]> RolesAsync(HttpClient client, Workspace ws, string tenant, CancellationToken ct) =>
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, tenant), ct), ct))
        .EnumerateArray().Select(r => r.GetProperty("name").GetString()!).ToArray();

    private Task<string[]> ChangesAsync(TenantEnvironment environment, CancellationToken ct) =>
        Engine(async m => (await m.UnpublishedAsync(environment, ct)).Select(c => c.Id).ToArray());

    private async Task<Dictionary<string, Guid>> OwnersAsync(Guid tenantId, Guid environmentId, CancellationToken ct)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        using var rls = RlsScope.Environment(tenantId, environmentId);
        return await db.SolutionComponents.IgnoreTenantFilter().Where(c => c.EnvironmentId == environmentId)
            .ToDictionaryAsync(c => $"{c.Kind}/{c.Key}", c => c.SolutionId, ct);
    }

    private async Task<string[]> FilesAtAsync(string repo, string branch, CancellationToken ct)
    {
        using var scope = _host.Services.CreateScope();
        await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(repo);
        var head = await git.ResolveAsync(branch, ct);
        return [.. (await git.ReadTreeAsync(head!, ct)).Keys];
    }

    [DockerFact]
    public async Task A_solution_takes_what_is_made_while_preferred_and_deploys_it_on_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await RoleAsync(client, ws, ws.Dev, "Workspace", ["content:read"], ct);

        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        hr.RepoFullName.Should().EndWith("/hr");
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        await RoleAsync(client, ws, ws.Dev, "Payroll", ["content:read"], ct);

        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        (await ChangesAsync(ws.DevEnv, ct)).Should().Equal(["roles/Workspace"], "made before HR was preferred: main's");
        (await ChangesAsync(hrDev, ct)).Should().Equal(["roles/Payroll"]);
        (await OwnersAsync(ws.ProdId, ws.DevId, ct)).Should().ContainKey("roles/Payroll").WhoseValue.Should().Be(hr.Id);

        var cut = await Engine(m => m.CutAsync(hrDev, "Payroll role", null, ws.Owner, null, ct));
        cut!.SolutionId.Should().Be(hr.Id);
        (await ChangesAsync(hrDev, ct)).Should().BeEmpty();
        (await ChangesAsync(ws.DevEnv, ct)).Should().Equal(["roles/Workspace"], "HR's cut takes nothing of main's");
        (await FilesAtAsync(hr.RepoFullName!, "development", ct)).Should().Contain(EnvironmentMigrator.ManifestPath)
            .And.Contain(f => f.StartsWith("roles/"), "the manifest stays as items are committed");

        // Production installs HR empty; HR's deployment brings exactly its own.
        var hrProd = await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        var pending = await Engine(m => m.PendingAsync(hrProd, hrDev, ct));
        pending.SelectMany(p => p.Changes).Select(c => c.Change.Id).Should().Equal(["roles/Payroll"]);
        await Engine(m => m.ApplyAsync(hrProd, hrDev, pending[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain("Payroll").And.NotContain("Workspace");
        (await OwnersAsync(ws.ProdId, ws.ProdId, ct)).Should().ContainKey("roles/Payroll").WhoseValue.Should().Be(hr.Id);
        (await Engine(m => m.PendingAsync(hrProd, hrDev, ct))).Should().BeEmpty();
        (await ChangesAsync(ws.ProdEnv, ct)).Should().BeEmpty("HR's item is not production's own work");
        (await Engine(m => m.HistoryAsync(hrProd, ct))).Select(h => h.Name).Should().ContainSingle().Which.Should().Be("Payroll role");
        (await Engine(m => m.HistoryAsync(ws.ProdEnv, ct))).Should().NotContain(h => h.Name == "Payroll role");

        // A new environment from development holds HR as development does.
        var qaId = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
            new { name = "qa", from = ws.DevId }), ct), ct)).GetProperty("id").GetGuid();
        var qa = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, qaId);
        await Engine(m => m.CopyAsync(qa, ws.DevEnv, ct));
        var hrQa = await Engine(m => m.SolutionViewAsync(qa, hr.Id, ct));
        hrQa.HeadCommit.Should().NotBeNull();
        (await OwnersAsync(ws.ProdId, qaId, ct)).Should().ContainKey("roles/Payroll");
        (await ChangesAsync(hrQa, ct)).Should().BeEmpty();
        (await ChangesAsync(qa, ct)).Should().BeEmpty("a copy starts with nothing unpublished");
        (await Engine(m => m.ReconcileAsync(ws.ProdId, ct))).Should().BeEmpty();
    }

    [DockerFact]
    public async Task A_solutions_deployment_that_fails_leaves_nothing_looking_like_its_targets_own_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "jobs", name = "Jobs", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        // The app is written before the connection, whose variable production lacks: the deployment fails there.
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.DevId}/variables/ATS_HOST", ws.Owner, ws.Dev,
            new { value = "dev.ats.invalid", secret = false }), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/connections/ats", ws.Owner, ws.Dev, new
        {
            name = "ATS", baseUrl = "https://dev.ats.invalid/api", authKind = "none", authName = (string?)null, secret = (string?)null,
            operations = new[] { "/jobs" }, refreshMinutes = 60,
        }), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/bindings", ws.Owner, ws.Dev,
            new { kind = "api-connections", key = "ats", path = "/BaseUrl", expression = "https://${{ vars.ATS_HOST }}/api" }), ct)).EnsureSuccessStatusCode();
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Recruiting", null, ws.Owner, null, ct));
        var hrProd = await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        var pending = await Engine(m => m.PendingAsync(hrProd, hrDev, ct));
        var failed = () => Engine(m => m.ApplyAsync(hrProd, hrDev, pending[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await failed.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.undone");

        // The app is switched off, not deleted: still HR's, so neither production's own work nor a conflict (hr-system-2, 2026-12-17).
        (await ChangesAsync(ws.ProdEnv, ct)).Should().BeEmpty();
        (await Engine(m => m.PendingAsync(hrProd, hrDev, ct))).Single().Changes.Select(c => c.Outcome).Should().NotContain(ChangeOutcome.Conflict);
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{ws.ProdId}/variables/ATS_HOST", ws.Owner, ws.Prod,
            new { value = "ats.invalid", secret = false }), ct)).EnsureSuccessStatusCode();
        var again = await Engine(m => m.PendingAsync(hrProd, hrDev, ct));
        await Engine(m => m.ApplyAsync(hrProd, hrDev, again[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await ChangesAsync(hrProd, ct)).Should().BeEmpty();
        (await ChangesAsync(ws.ProdEnv, ct)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task An_item_moves_between_solutions_and_its_old_owner_never_deletes_it_downstream()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await RoleAsync(client, ws, ws.Dev, "Payroll", ["content:read"], ct);
        var first = await Engine(m => m.CutAsync(ws.DevEnv, "Payroll", null, ws.Owner, null, ct));
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, first!.MigrationId, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Payroll", hr.Id, null, ct));
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        (await ChangesAsync(ws.DevEnv, ct)).Should().BeEmpty("the move is committed in both repositories");
        (await ChangesAsync(hrDev, ct)).Should().BeEmpty();
        (await FilesAtAsync(hr.RepoFullName!, "development", ct)).Should().Contain(f => f.StartsWith("roles/"));

        // Main's removal reaches production as a change to an item HR holds there: skipped, never a delete.
        var hrProd = await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        var hrPending = await Engine(m => m.PendingAsync(hrProd, hrDev, ct));
        await Engine(m => m.ApplyAsync(hrProd, hrDev, hrPending[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await OwnersAsync(ws.ProdId, ws.ProdId, ct)).Should().ContainKey("roles/Payroll").WhoseValue.Should().Be(hr.Id, "taken over from main");
        var mainPending = await Engine(m => m.PendingAsync(ws.ProdEnv, ws.DevEnv, ct));
        mainPending.SelectMany(p => p.Changes).Should().OnlyContain(c => c.Outcome == ChangeOutcome.Local);
        await Engine(m => m.ApplyAsync(ws.ProdEnv, ws.DevEnv, mainPending[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain("Payroll");
        (await ChangesAsync(ws.ProdEnv, ct)).Should().BeEmpty();
        (await FilesAtAsync((await Engine(m => m.SolutionViewAsync(ws.ProdEnv, hr.Id, ct))).Solution!.RepoFullName!, "production", ct))
            .Should().Contain(f => f.StartsWith("roles/"));

        // And back to main: HR's repository no longer holds it.
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Payroll", null, null, ct));
        (await FilesAtAsync(hr.RepoFullName!, "development", ct)).Should().NotContain(f => f.StartsWith("roles/"));
        (await ChangesAsync(ws.DevEnv, ct)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task An_item_moved_on_is_never_deleted_downstream_by_the_solution_it_left_deploying_first()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var applier = new EnvironmentApplier(ws.Owner, false);
        async Task DeployAsync(TenantEnvironment target, TenantEnvironment source)
        {
            var pending = await Engine(m => m.PendingAsync(target, source, ct));
            if (pending.Count > 0) await Engine(m => m.ApplyAsync(target, source, pending[^1].Migration.MigrationId, new Dictionary<string, string>(), applier, ct));
        }
        await RoleAsync(client, ws, ws.Dev, "Payroll", ["content:read"], ct);
        await RoleAsync(client, ws, ws.Dev, "Audit", ["content:read"], ct);
        await Engine(m => m.CutAsync(ws.DevEnv, "Roles", null, ws.Owner, null, ct));
        await DeployAsync(ws.ProdEnv, ws.DevEnv);

        // HR takes both and deploys Audit's take-over before Audit moves on; Payroll moves on first.
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        var ops = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "ops", "Ops", null, ct));
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Audit", hr.Id, null, ct));
        var (hrDev, opsDev) = (await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct)), await Engine(m => m.SolutionViewAsync(ws.DevEnv, ops.Id, ct)));
        var hrProd = await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        var opsProd = await Engine(m => m.InstallAsync(ops, ws.ProdEnv, ct));
        await DeployAsync(hrProd, hrDev);
        (await OwnersAsync(ws.ProdId, ws.ProdId, ct))["roles/Audit"].Should().Be(hr.Id);
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Payroll", hr.Id, null, ct));
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Payroll", ops.Id, null, ct));
        await Engine(m => m.MoveAsync(ws.DevEnv, "roles", "Audit", ops.Id, null, ct));

        // The solutions they left deploy first: main, then HR. Neither deletes what only moved on.
        (await Engine(m => m.PendingAsync(ws.ProdEnv, ws.DevEnv, ct))).SelectMany(p => p.Changes)
            .Should().OnlyContain(c => c.Outcome == ChangeOutcome.Local);
        await DeployAsync(ws.ProdEnv, ws.DevEnv);
        (await Engine(m => m.PendingAsync(hrProd, hrDev, ct))).SelectMany(p => p.Changes)
            .Should().OnlyContain(c => c.Outcome == ChangeOutcome.Local, "HR's history only passes the roles on");
        await DeployAsync(hrProd, hrDev);
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain(["Payroll", "Audit"]);
        var owners = await OwnersAsync(ws.ProdId, ws.ProdId, ct);
        owners.Should().NotContainKey("roles/Audit", "HR let go of it: main holds it until Ops deploys");
        owners.Should().NotContainKey("roles/Payroll");

        // The new owner brings them: found already here, now its own.
        await DeployAsync(opsProd, opsDev);
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain(["Payroll", "Audit"]);
        owners = await OwnersAsync(ws.ProdId, ws.ProdId, ct);
        (owners["roles/Payroll"], owners["roles/Audit"]).Should().Be((ops.Id, ops.Id));
        (await ChangesAsync(opsProd, ct)).Should().BeEmpty();
        (await ChangesAsync(await Engine(m => m.SolutionViewAsync(ws.ProdEnv, hr.Id, ct)), ct)).Should().BeEmpty();
    }

    [DockerFact]
    public async Task The_console_works_on_one_solution_along_its_own_pipeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        async Task<JsonElement> Send(HttpMethod method, string url, string tenant, object? body = null) =>
            await JsonAsync(await client.SendAsync(Req(method, url, ws.Owner, tenant, body), ct), ct);

        var created = await Send(HttpMethod.Post, "/api/admin/solutions", ws.Dev, new { uniqueName = "hr", displayName = "HR" });
        var hr = created.GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/solutions/preferred", ws.Owner, ws.Dev, new { solution = hr }), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await RoleAsync(client, ws, ws.Dev, "Payroll", ["content:read"], ct);

        (await Send(HttpMethod.Get, "/api/admin/environments/changes", ws.Dev)).EnumerateArray().Should().BeEmpty();
        (await Send(HttpMethod.Get, $"/api/admin/environments/changes?solution={hr}", ws.Dev)).EnumerateArray()
            .Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Payroll");
        (await Send(HttpMethod.Get, $"/api/admin/solutions/{hr}/items", ws.Dev)).EnumerateArray()
            .Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/Payroll");
        var cut = await Send(HttpMethod.Post, "/api/admin/environments/migrations", ws.Dev, new { name = "Payroll", solution = hr });

        // Not installed in production yet: a conflict naming why, not a server error.
        var refused = await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}&solution={hr}", ws.Owner, ws.Prod), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("solutionNotInstalled");

        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr}/install", ws.Owner, ws.Prod, new { }), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK, "the install job ran");
        var listed = await Send(HttpMethod.Get, "/api/admin/solutions", ws.Prod);
        var hrRow = listed.GetProperty("solutions").EnumerateArray().Single(s => s.GetProperty("uniqueName").GetString() == "hr");
        hrRow.GetProperty("installs").EnumerateArray().Select(i => i.GetProperty("environmentId").GetGuid()).Should().BeEquivalentTo([ws.DevId, ws.ProdId]);
        hrRow.GetProperty("installedHere").GetBoolean().Should().BeTrue();
        listed.GetProperty("solutions")[0].GetProperty("isMain").GetBoolean().Should().BeTrue();

        // Production's HR pipeline starts as production's own (from development).
        var pending = await Send(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}&solution={hr}", ws.Prod);
        pending.EnumerateArray().Select(p => p.GetProperty("migration").GetProperty("name").GetString()).Should().Equal("Payroll");
        (await Send(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}", ws.Prod)).EnumerateArray().Should().BeEmpty("main has nothing new");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/pending/apply", ws.Owner, ws.Prod,
            new { from = ws.DevId, upTo = cut.GetProperty("migrationId").GetGuid(), solution = hr }), ct)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        // Its pipeline is its own to change; main's is the environment's.
        var pipeline = await Send(HttpMethod.Patch, $"/api/admin/solutions/{hr}/pipeline", ws.Prod, new { promotesFrom = Array.Empty<Guid>() });
        pipeline.GetProperty("promotesFrom").EnumerateArray().Should().BeEmpty();
        (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={ws.DevId}&solution={hr}", ws.Owner, ws.Prod), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "production no longer takes HR from development");
    }

    [DockerFact]
    public async Task A_solutions_manifest_says_what_it_needs_from_outside()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, ws.Dev,
            new { pluginId = "blog", slug = "news", name = "News for ${{ vars.COMPANY }}", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "News", null, ws.Owner, null, ct));

        using var scope = _host.Services.CreateScope();
        await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!);
        var manifest = SolutionManifest.Read(await git.ReadTreeAsync((await git.ResolveAsync("development", ct))!, ct))!;
        (manifest.Id, manifest.UniqueName).Should().Be((hr.Id, "hr"));
        manifest.Requires.Plugins.Should().Equal("blog");
        manifest.Variables.Should().Equal(new SolutionManifest.Variable("COMPANY", false));
    }

    [DockerFact]
    public async Task A_link_reference_points_each_stage_at_its_own_service()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        async Task<Guid> ServiceAsync(string name)
        {
            var id = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod,
                new { name, service = true, empty = true }), ct), ct)).GetProperty("id").GetGuid();
            (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", ws.Owner, $"{ws.Prod}/{name}",
                new { pluginId = "blog", slug = "invoices", name = "Invoices", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
            return id;
        }
        var (billingDev, billingProd) = (await ServiceAsync("billing-dev"), await ServiceAsync("billing-prod"));
        foreach (var (env, target) in new[] { (ws.DevId, billingDev), (ws.ProdId, billingProd) })
        {
            (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{env}/link-references", ws.Owner, ws.Prod,
                new Dictionary<string, Guid> { ["billing"] = target }), ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{ws.DevId}/links", ws.Owner, ws.Prod,
            new { kind = "contracts", targetEnvironmentId = billingDev, targetKey = "invoices", grants = new[] { "blog.posts/Get" } }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var devEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.DevId);
        (await ChangesAsync(devEnv, ct)).Should().Contain("links/contracts/billing/invoices", "named by its reference, not its environment");
        var cut = await Engine(m => m.CutAsync(devEnv, "Use billing", null, ws.Owner, null, ct));
        var prodEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.ProdId);
        await Engine(m => m.ApplyAsync(prodEnv, devEnv, cut!.MigrationId, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));

        var prodLinks = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/{ws.ProdId}/links", ws.Owner, ws.Prod), ct), ct);
        prodLinks.EnumerateArray().Single().GetProperty("targetEnvironmentId").GetGuid().Should().Be(billingProd, "production's own billing");
        (await ChangesAsync(prodEnv, ct)).Should().BeEmpty();
    }

    /// <summary>
    /// Makes version <paramref name="version"/> of a solution from development, as the console does
    /// (a job, asked from production), and downloads its package.
    /// </summary>
    [DockerFact]
    public async Task Versions_compare_deploy_by_tag_and_a_solution_is_renamed_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        await RoleAsync(client, ws, ws.Dev, "Payroll", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        var first = await Engine(m => m.CutAsync(hrDev, "Payroll role", null, ws.Owner, null, ct));
        await VersionAsync(client, ws, hr.Id, "1.0", ct);
        await RoleAsync(client, ws, ws.Dev, "Payroll leads", ["content:read"], ct);
        hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Payroll leads", null, ws.Owner, null, ct));
        await VersionAsync(client, ws, hr.Id, "1.1", ct);

        // What 1.1 added to 1.0, and what one commit changed: read from the repository.
        var compare = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{hr.Id}/compare?from=1.0&to=1.1", ws.Owner, ws.Dev), ct), ct);
        compare.EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal(["roles/Payroll leads"]);
        var commit = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{hr.Id}/commits/{first!.CommitSha}", ws.Owner, ws.Dev), ct), ct);
        commit.EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Contain("roles/Payroll");
        (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{hr.Id}/compare?from=1.0&to=..%2Fx", ws.Owner, ws.Dev), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Production takes version 1.0, by its tag, without taking 1.1.
        await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        var pending = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?version=1.0&solution={hr.Id}", ws.Owner, ws.Prod), ct), ct);
        var upTo = pending.EnumerateArray().Last().GetProperty("migration").GetProperty("migrationId").GetGuid();
        var applied = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/pending/apply", ws.Owner, ws.Prod,
            new { version = "1.0", upTo, resolutions = new Dictionary<string, string>(), solution = hr.Id }), ct);
        await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, applied, ct);
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain("Payroll").And.NotContain("Payroll leads");
        async Task<string?> InstalledAsync(Guid environment) =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions", ws.Owner, ws.Prod), ct), ct)).GetProperty("solutions")
            .EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == hr.Id).GetProperty("installs").EnumerateArray()
            .Single(i => i.GetProperty("environmentId").GetGuid() == environment).GetProperty("version").GetString();
        (await InstalledAsync(ws.ProdId)).Should().Be("1.0", "production holds what 1.0 holds");

        // Then 1.1, and a rollback back to 1.0; a commit past a version is at none.
        var hrProd = await Engine(m => m.SolutionViewAsync(ws.ProdEnv, hr.Id, ct));
        var toNewest = await Engine(m => m.PendingAsync(hrProd, hrDev, ct));
        await Engine(m => m.ApplyAsync(hrProd, hrDev, toNewest[^1].Migration.MigrationId, new Dictionary<string, string>(),
            new EnvironmentApplier(ws.Owner, false), ct));
        (await InstalledAsync(ws.ProdId)).Should().Be("1.1");
        hrProd = await Engine(m => m.SolutionViewAsync(ws.ProdEnv, hr.Id, ct));
        var last = (await Engine(m => m.HistoryAsync(hrProd, ct))).First();
        await Engine(m => m.RollbackAsync(hrProd, last.MigrationId, new Dictionary<string, string>(), new EnvironmentApplier(ws.Owner, false), ct));
        (await InstalledAsync(ws.ProdId)).Should().Be("1.0", "rolled back to what 1.0 holds");
        await RoleAsync(client, ws, ws.Dev, "Payroll clerks", ["content:read"], ct);
        hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Clerks", null, ws.Owner, null, ct));
        (await InstalledAsync(ws.DevId)).Should().BeNull("development moved past 1.1");

        // Renamed for people; its unique name stays.
        var renamed = await JsonAsync(await client.SendAsync(Req(new HttpMethod("PATCH"), $"/api/admin/solutions/{hr.Id}", ws.Owner, ws.Prod,
            new { displayName = "People", description = "HR and payroll" }), ct), ct);
        renamed.GetProperty("displayName").GetString().Should().Be("People");

        // Deleted only once installed nowhere; its repository is archived, its versions go.
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/solutions/{hr.Id}", ws.Owner, ws.Prod), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        foreach (var env in new[] { ws.ProdId, ws.DevId })
        {
            var gone = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr.Id}/uninstall", ws.Owner, ws.Prod,
                new { environment = env, confirmRemovals = true }), ct);
            gone.IsSuccessStatusCode.Should().BeTrue(await gone.Content.ReadAsStringAsync(ct));
        }
        var deleted = await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/solutions/{hr.Id}", ws.Owner, ws.Prod), ct);
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync(ct));
        var list = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions", ws.Owner, ws.Prod), ct), ct);
        list.GetProperty("solutions").EnumerateArray().Should().NotContain(s => s.GetProperty("id").GetGuid() == hr.Id);
    }

    private static async Task<byte[]> VersionAsync(HttpClient client, Workspace ws, Guid solution, string version, CancellationToken ct)
    {
        var made = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{solution}/versions", ws.Owner, ws.Prod,
            new { version, notes = $"Release {version}", environment = ws.DevId }), ct);
        made.StatusCode.Should().Be(HttpStatusCode.OK, await made.Content.ReadAsStringAsync(ct));
        var file = await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{solution}/versions/{version}/package", ws.Owner, ws.Prod), ct);
        file.StatusCode.Should().Be(HttpStatusCode.OK);
        return await file.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Uploads a package into <paramref name="ws"/>, plans it into development, and imports it: the console's three calls.</summary>
    private static async Task<(JsonElement Plan, HttpResponseMessage Import)> ImportAsync(HttpClient client, Workspace ws, byte[] package, object choices, CancellationToken ct)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(package), "file", "package.zip" } };
        var upload = Req(HttpMethod.Post, "/api/admin/solutions/uploads", ws.Owner, ws.Prod);
        upload.Content = form;
        var uploadId = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("uploadId").GetGuid();
        return await ImportAsync(client, ws, new { uploadId }, choices, ct);
    }

    private static async Task<(JsonElement Plan, HttpResponseMessage Import)> ImportAsync(HttpClient client, Workspace ws, object source, object choices, CancellationToken ct)
    {
        var plan = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import/plan", ws.Owner, ws.Prod,
            new { source, environment = ws.DevId }), ct), ct);
        var import = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import", ws.Owner, ws.Prod,
            new { source, environment = ws.DevId, choices }), ct);
        return (plan, import);
    }

    [DockerFact]
    public async Task A_change_to_a_solution_is_previewed_on_its_own_and_its_preview_goes_once_merged_or_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        await RoleAsync(client, ws, ws.Dev, "hr-clerk", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Clerk", null, ws.Owner, null, ct));
        var before = (await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct))).HeadCommit!;

        // Started from development, with a preview: a branch at development's head, and an environment following it.
        var started = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr.Id}/changes", ws.Owner, ws.Prod,
            new { environment = ws.DevId, branch = "feature/pay", preview = true }), ct), ct);
        var name = PreviewNames.NameOf(PreviewNames.KeyOf(hr, "feature/pay"));
        name.Should().NotBe(PreviewNames.NameOf("hr/feature/pay"), "main's branch hr/feature/pay is another branch, previewed apart");
        started.GetProperty("preview").GetString().Should().Be(name);
        var branches = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/branches?solution={hr.Id}", ws.Owner, ws.Dev), ct), ct);
        branches.EnumerateArray().Single(b => b.GetProperty("name").GetString() == "feature/pay").GetProperty("preview").GetString().Should().Be(name);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr.Id}/changes", ws.Owner, ws.Prod,
            new { environment = ws.DevId, branch = "development", preview = false }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        // A push to the branch shows in the preview at once; main there follows nothing.
        await RoleAsync(client, ws, ws.Dev, "hr-lead", ["content:read"], ct);
        await Engine(m => m.CutAsync(hrDev, "Lead", null, ws.Owner, null, ct));
        var lead = (await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct))).HeadCommit!;
        using (var scope = _host.Services.CreateScope())
        await using (var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!))
        {
            (await git.PushAsync("feature/pay", lead, before, ct)).Should().BeTrue();
        }
        async Task<JsonElement> PushedAsync(string sha, string branch)
        {
            using var scope = _host.Services.CreateScope();
            var job = await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Jobs.IJobQueue>().EnqueueAsync(new Dcms.Shared.Jobs.JobSpec(
                EnvironmentJobKinds.ValidatePush, ws.ProdId, new ConfigValidatePushPayload(hr.RepoFullName!, sha, branch), "jobs.kinds.configValidate.title"), ct);
            return await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, job.Id, ct);
        }
        var pushed = await PushedAsync(lead, "feature/pay");
        pushed.GetProperty("deployed").EnumerateArray().Select(d => d.GetString())
            .Should().Contain(d => d!.StartsWith(name + ": previewed"), pushed.ToString());
        (await RolesAsync(client, ws, $"{ws.Prod}/{name}", ct)).Should().Contain(["hr-clerk", "hr-lead"]);

        // What is committed in the preview goes onto the branch it follows, so the change carries it
        // (hr-system-2, 2026-12-17: it stayed on the preview's own branch, and a merge left it out).
        var inPreview = $"{ws.Prod}/{name}";
        var leadRole = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, inPreview), ct), ct))
            .EnumerateArray().Single(r => r.GetProperty("name").GetString() == "hr-lead").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{leadRole}", ws.Owner, inPreview,
            new { name = "hr-lead", permissions = new[] { "content:read", "media:read" } }), ct)).EnsureSuccessStatusCode();
        var previewId = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct))
            .GetProperty("environments").EnumerateArray().Single(e => e.GetProperty("name").GetString() == name).GetProperty("id").GetGuid();
        var previewEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, previewId);
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(previewEnv, hr.Id, ct), "Lead sees media", null, ws.Owner, null, ct));
        var previewHead = (await Engine(m => m.SolutionViewAsync(previewEnv, hr.Id, ct))).HeadCommit!;
        using (var scope = _host.Services.CreateScope())
        await using (var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!))
        {
            (await git.ResolveAsync("feature/pay", ct)).Should().Be(previewHead);
        }

        // Production takes the branch whole: merged, so its preview goes, and the branches it kept with it.
        await Engine(m => m.InstallAsync(hr, ws.ProdEnv, ct));
        using (RlsScope.Tenant(ws.ProdId))
        using (var scope = _host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().SolutionEnvironments.IgnoreTenantFilter()
                .Where(s => s.EnvironmentId == ws.ProdId && s.SolutionId == hr.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.BranchSources, "feature/*"), ct);
        }
        var pending = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?branch=feature%2Fpay&solution={hr.Id}", ws.Owner, ws.Prod), ct), ct);
        var upTo = pending.EnumerateArray().Last().GetProperty("migration").GetProperty("migrationId").GetGuid();
        var applied = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/pending/apply", ws.Owner, ws.Prod,
            new { branch = "feature/pay", upTo, resolutions = new Dictionary<string, string>(), solution = hr.Id }), ct);
        (await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, applied, ct)).GetProperty("previewRemoved").GetBoolean().Should().BeTrue();
        (await RolesAsync(client, ws, ws.Prod, ct)).Should().Contain("hr-lead");
        async Task<List<string>> EnvironmentNamesAsync() =>
            [.. (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", ws.Owner, ws.Prod), ct), ct))
                .GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString()!)];
        (await EnvironmentNamesAsync()).Should().NotContain(name);
        using (var scope = _host.Services.CreateScope())
        await using (var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!))
        {
            (await git.ListRefsAsync("heads", ct)).Keys.Should().NotContain(name, "the preview's own branch went with it").And.Contain("feature/pay");
        }

        // Another change, never merged: deleting its branch deletes its preview.
        var other = PreviewNames.NameOf(PreviewNames.KeyOf(hr, "feature/two"));
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr.Id}/changes", ws.Owner, ws.Prod,
            new { environment = ws.DevId, branch = "feature/two", preview = true }), ct), ct)).GetProperty("preview").GetString().Should().Be(other);
        // As Forgejo says it: its own `delete` event, the branch's short name, no `after`.
        var deletion = System.Text.Json.JsonSerializer.Serialize(new { @ref = "feature/two", ref_type = "branch", repository = new { full_name = hr.RepoFullName } });
        var hook = new HttpRequestMessage(HttpMethod.Post, "/api/internal/git/webhook") { Content = new StringContent(deletion, System.Text.Encoding.UTF8, "application/json") };
        hook.Headers.Add("X-Forgejo-Event", "delete");
        var secret = _host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Forgejo:WebhookSecret"]!;
        hook.Headers.Add("X-Gitea-Signature", Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes(deletion))).ToLowerInvariant());
        var heard = await JsonAsync(await client.SendAsync(hook, ct), ct);
        (await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, heard.GetProperty("jobId").GetGuid(), ct))
            .GetProperty("previewRemoved").GetBoolean().Should().BeTrue(heard.ToString());
        (await EnvironmentNamesAsync()).Should().NotContain(other);
    }

    [DockerFact]
    public async Task A_package_goes_into_a_new_empty_environment_once_its_branch_is_made()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Roles", null, from.Owner, null, ct));
        var v1 = await VersionAsync(client, from, hr.Id, "1.0", ct);

        // In a workspace in git, an empty environment takes a package once a job has made its own branch.
        var made = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", to.Owner, to.Prod,
            new { name = "trial", empty = true }), ct), ct);
        var trial = made.GetProperty("id").GetGuid();
        made.GetProperty("ready").GetBoolean().Should().BeTrue("an empty environment is open at once");
        made.GetProperty("headCommit").ValueKind.Should().Be(JsonValueKind.Null, "its branch is a job's to make");
        var form = new MultipartFormDataContent { { new ByteArrayContent(v1), "file", "package.zip" } };
        var upload = Req(HttpMethod.Post, "/api/admin/solutions/uploads", to.Owner, to.Prod);
        upload.Content = form;
        var source = new { uploadId = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("uploadId").GetGuid() };
        var early = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import", to.Owner, to.Prod, new { source, environment = trial, choices = new { } }), ct);
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await early.Content.ReadAsStringAsync(ct)).Should().Contain("environments.errors.notReady");

        Guid copy;
        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Platform())
        {
            copy = await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Jobs.JobsDbContext>().Jobs.IgnoreQueryFilters().AsNoTracking()
                .Where(j => j.Kind == EnvironmentJobKinds.Copy && j.EnvironmentId == trial).Select(j => j.Id).SingleAsync(ct);
        }
        await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, copy, ct);
        var opened = await EnvironmentTarget.LoadAsync(_host.Services, to.ProdId, trial);
        (opened.IsReady, opened.HeadCommit is not null).Should().Be((true, true));
        (await RolesAsync(client, to, $"{to.Prod}/trial", ct)).Should().NotContain("hr-clerk", "it starts with nothing");

        var imported = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import", to.Owner, to.Prod, new { source, environment = trial, choices = new { } }), ct);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(ct));
        (await RolesAsync(client, to, $"{to.Prod}/trial", ct)).Should().Contain("hr-clerk");
        (await RolesAsync(client, to, to.Prod, ct)).Should().NotContain("hr-clerk", "only the new environment took it");
    }

    [DockerFact]
    public async Task A_clash_with_another_solutions_item_is_cleared_by_renaming_it_on_import()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Roles", null, from.Owner, null, ct));
        var v1 = await VersionAsync(client, from, hr.Id, "1.0", ct);

        // The target's own solution already owns a role of that name.
        var people = await Engine(m => m.CreateSolutionAsync(to.DevEnv, "people", "People", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(to.DevEnv, people.Id, ct));
        await RoleAsync(client, to, to.Dev, "hr-clerk", ["media:read"], ct);
        await Engine(m => m.SetPreferredSolutionAsync(to.DevEnv, null, ct));

        var (plan, refused) = await ImportAsync(client, to, v1, new { }, ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var clash = plan.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "hr-clerk");
        clash.GetProperty("action").GetString().Should().Be("blocked");
        clash.GetProperty("renamable").GetBoolean().Should().BeTrue("a role keeps its identity across a rename and nothing points at it");
        clash.GetProperty("current").ValueKind.Should().Be(JsonValueKind.Object, "what is there now is shown beside what comes");

        // Re-planned with the new key, it is an addition; imported so, both roles stand.
        var form = new MultipartFormDataContent { { new ByteArrayContent(v1), "file", "package.zip" } };
        var upload = Req(HttpMethod.Post, "/api/admin/solutions/uploads", to.Owner, to.Prod);
        upload.Content = form;
        var source = new { uploadId = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("uploadId").GetGuid() };
        var choices = new { renames = new Dictionary<string, string> { ["roles/hr-clerk"] = "hr-clerk-imported" } };
        var renamed = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import/plan", to.Owner, to.Prod,
            new { source, environment = to.DevId, choices }), ct), ct);
        renamed.GetProperty("blockers").EnumerateArray().Should().BeEmpty();
        var item = renamed.GetProperty("items").EnumerateArray().Single();
        (item.GetProperty("key").GetString(), item.GetProperty("action").GetString(), item.GetProperty("renamedFrom").GetString())
            .Should().Be(("hr-clerk-imported", "add", "hr-clerk"));
        var imported = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import", to.Owner, to.Prod,
            new { source, environment = to.DevId, choices }), ct);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(ct));
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain(["hr-clerk", "hr-clerk-imported"]);
        (await OwnersAsync(to.ProdId, to.DevId, ct))["roles/hr-clerk"].Should().Be(people.Id);

        // Only what may be renamed is.
        var bad = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import/plan", to.Owner, to.Prod,
            new { source = new { catalogName = "x", catalogVersion = "1.0" }, environment = to.DevId }), ct);
        bad.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [DockerFact]
    public async Task What_is_here_outside_any_solution_is_asked_about_and_nothing_is_written_until_it_is()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Roles", null, from.Owner, null, ct));
        var v1 = await VersionAsync(client, from, hr.Id, "1.0", ct);
        // The target has its own hr-clerk, in no solution.
        await RoleAsync(client, to, to.Dev, "hr-clerk", ["media:read"], ct);
        async Task<string[]> Permissions() =>
            [.. (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", to.Owner, to.Dev), ct), ct))
                .EnumerateArray().Single(r => r.GetProperty("name").GetString() == "hr-clerk").GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];

        // ADR 0048: the plan asks; an import that is not told refuses before it writes anything.
        var (plan, refused) = await ImportAsync(client, to, v1, new { }, ct);
        var item = plan.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "hr-clerk");
        item.GetProperty("action").GetString().Should().Be("takeOver");
        item.GetProperty("choices").EnumerateArray().Select(c => c.GetString()).Should().Equal("take", "keep");
        plan.GetProperty("blockers").EnumerateArray().Should().BeEmpty();
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("decisionNeeded");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions", to.Owner, to.Dev), ct), ct))
            .GetProperty("solutions").EnumerateArray().Select(s => s.GetProperty("uniqueName").GetString()).Should().NotContain("hr");

        // Kept: the role stays as it is here.
        var (_, kept) = await ImportAsync(client, to, v1, new { decisions = new Dictionary<string, string> { ["roles/hr-clerk"] = "keep" } }, ct);
        kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync(ct));
        (await Permissions()).Should().Equal("media:read");
    }

    [DockerFact]
    public async Task Taking_the_packages_item_over_an_edit_here_takes_it_as_the_package_has_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        await RoleAsync(client, from, from.Dev, "hr-lead", ["content:read"], ct);
        async Task Cut() => await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, hr.Id, ct), "Roles", null, from.Owner, null, ct));
        await Cut();
        // Unmanaged: its items may be edited here.
        var (_, first) = await ImportAsync(client, to, await VersionAsync(client, from, hr.Id, "1.0", ct), new { managed = false }, ct);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(ct));

        async Task<JsonElement> Role(Workspace ws, string tenant, string name = "hr-clerk") =>
            (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", ws.Owner, tenant), ct), ct))
            .EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);
        async Task Edit(Workspace ws, string tenant, string[] permissions, string name = "hr-clerk") =>
            (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/roles/{(await Role(ws, tenant, name)).GetProperty("id").GetGuid()}", ws.Owner, tenant,
                new { name, permissions }), ct)).EnsureSuccessStatusCode();
        // Here, an edit; in the package's next version, another that merges with it cleanly.
        await Edit(to, to.Dev, ["content:read", "audit:read"]);
        // And an edit here to a role the next version leaves as it was: no question, the edit stays.
        await Edit(to, to.Dev, ["content:read", "media:read"], "hr-lead");
        await Edit(from, from.Dev, ["content:read", "media:read"]);
        await Cut();
        var v11 = await VersionAsync(client, from, hr.Id, "1.1", ct);

        var (plan, _) = await ImportAsync(client, to, v11, new { }, ct);
        var item = plan.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "hr-clerk");
        item.GetProperty("localEdit").GetBoolean().Should().BeTrue();
        var lead = plan.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "hr-lead");
        lead.GetProperty("action").GetString().Should().Be("unchanged");
        lead.GetProperty("choices").ValueKind.Should().Be(JsonValueKind.Null);
        // Taken: the package's role, not the two merged.
        var (_, taken) = await ImportAsync(client, to, v11, new { managed = false, decisions = new Dictionary<string, string> { ["roles/hr-clerk"] = "take" } }, ct);
        taken.StatusCode.Should().Be(HttpStatusCode.OK, await taken.Content.ReadAsStringAsync(ct));
        (await Role(to, to.Dev)).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).Should().BeEquivalentTo(["content:read", "media:read"]);
        (await Role(to, to.Dev, "hr-lead")).GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).Should().BeEquivalentTo(["content:read", "media:read"]);
    }

    [DockerFact]
    public async Task A_site_imported_with_a_package_is_edited_and_published_in_its_new_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        async Task<Guid> Publish(Workspace ws, string tenant, Guid? site, string page, string text)
        {
            var id = site ?? (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", ws.Owner, tenant,
                new { name = "Careers", renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
            if (site is null) (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{id}/git/provision", ws.Owner, tenant), ct)).EnsureSuccessStatusCode();
            var branch = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{id}/git", ws.Owner, tenant), ct), ct)).GetProperty("branch").GetString()!;
            (await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{id}/ide?branch={Uri.EscapeDataString(branch)}", ws.Owner, tenant), ct)).EnsureSuccessStatusCode();
            var written = await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/sites/{id}/ide/files?branch={Uri.EscapeDataString(branch)}", ws.Owner, tenant,
                new { put = new Dictionary<string, object> { [page] = new { content = text, baseHash = (string?)null } } }), ct);
            written.IsSuccessStatusCode.Should().BeTrue(await written.Content.ReadAsStringAsync(ct));
            var committed = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{id}/git/commit", ws.Owner, tenant,
                new { branch, targetBranch = (string?)null, newBranch = (string?)null, message = text }), ct);
            committed.IsSuccessStatusCode.Should().BeTrue(await committed.Content.ReadAsStringAsync(ct));
            var published = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{id}/publish?branch={Uri.EscapeDataString(branch)}", ws.Owner, tenant), ct);
            published.IsSuccessStatusCode.Should().BeTrue(await published.Content.ReadAsStringAsync(ct));
            return id;
        }
        await Publish(from, from.Dev, null, "pages/home.html", "<h1>Careers</h1>");
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, hr.Id, ct), "Careers site", null, from.Owner, null, ct));
        var (_, imported) = await ImportAsync(client, to, await VersionAsync(client, from, hr.Id, "1.0", ct), new { managed = false }, ct);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(ct));

        // test1, 2026-12-17: the imported site's working and live branches had no history in common,
        // so its first publish there failed ("refusing to merge unrelated histories").
        var site = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/sites", to.Owner, to.Dev), ct), ct))
            .EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Careers").GetProperty("id").GetGuid();
        await Publish(to, to.Dev, site, "pages/about.html", "<h1>About us, written here</h1>");
    }

    [DockerFact]
    public async Task An_environment_is_exported_as_a_solution_and_installs_in_another_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        await RoleAsync(client, from, from.Dev, "hr-lead", ["media:read"], ct);

        // ADR 0048: one step: the solution, its items moved in, committed and versioned.
        var exported = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/export-environment", from.Owner, from.Prod,
            new { uniqueName = "hr", displayName = "HR", environment = from.DevId, items = new[] { "roles/hr-clerk" } }), ct);
        exported.StatusCode.Should().Be(HttpStatusCode.OK, await exported.Content.ReadAsStringAsync(ct));
        var hr = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions", from.Owner, from.Dev), ct), ct))
            .GetProperty("solutions").EnumerateArray().Single(s => s.GetProperty("uniqueName").GetString() == "hr").GetProperty("id").GetGuid();
        var owners = await OwnersAsync(from.ProdId, from.DevId, ct);
        owners["roles/hr-clerk"].Should().Be(hr);
        owners.Should().NotContainKey("roles/hr-lead", "only the items named went into it");
        var file = await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{hr}/versions/1.0.0/package", from.Owner, from.Prod), ct);
        file.StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, imported) = await ImportAsync(client, to, await file.Content.ReadAsByteArrayAsync(ct), new { }, ct);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(ct));
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain("hr-clerk").And.NotContain("hr-lead");

        // With no items named, everything the environment still holds itself goes; what solutions hold stays theirs.
        var rest = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/export-environment", from.Owner, from.Prod,
            new { uniqueName = "ops", environment = from.DevId }), ct);
        rest.StatusCode.Should().Be(HttpStatusCode.OK, await rest.Content.ReadAsStringAsync(ct));
        owners = await OwnersAsync(from.ProdId, from.DevId, ct);
        owners["roles/hr-clerk"].Should().Be(hr);
        owners["roles/hr-lead"].Should().NotBe(hr);
        // A system role is each workspace's own: left out of the export, and moved into no solution.
        owners.Should().NotContainKey("roles/Member");
        var moved = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr}/items", from.Owner, from.Dev,
            new { kind = "roles", key = "Member" }), ct);
        moved.IsSuccessStatusCode.Should().BeFalse();
        (await moved.Content.ReadAsStringAsync(ct)).Should().Contain("systemItem");
    }

    [DockerFact]
    public async Task A_package_imports_upgrades_and_uninstalls_in_another_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "hr-clerk", ["content:read"], ct);
        await RoleAsync(client, from, from.Dev, "hr-lead", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Roles", null, from.Owner, null, ct));

        var v1 = await VersionAsync(client, from, hr.Id, "1.0", ct);
        var again = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{hr.Id}/versions", from.Owner, from.Prod,
            new { version = "1.0", environment = from.DevId }), ct);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await again.Content.ReadAsStringAsync(ct)).Should().Contain("environments.errors.versionNotHigher");
        var versions = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{hr.Id}/versions", from.Owner, from.Prod), ct), ct);
        versions.EnumerateArray().Single().GetProperty("notes").GetString().Should().Be("Release 1.0");

        var (plan, import) = await ImportAsync(client, to, v1, new { }, ct);
        plan.GetProperty("blockers").EnumerateArray().Should().BeEmpty();
        plan.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("key").GetString(), i.GetProperty("action").GetString()))
            .Should().BeEquivalentTo(new[] { ("hr-clerk", "add"), ("hr-lead", "add") });
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));
        var imported = (await import.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("solutionId").GetGuid();
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain(["hr-clerk", "hr-lead"]);
        imported.Should().NotBe(hr.Id, "a workspace's solution has its own id").And.NotBe(Guid.Empty);
        (await OwnersAsync(to.ProdId, to.DevId, ct))["roles/hr-lead"].Should().Be(imported);
        (await ChangesAsync(to.DevEnv, ct)).Should().BeEmpty("an import leaves nothing unpublished");
        var kept = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/solutions/{imported}/versions", to.Owner, to.Prod), ct), ct);
        kept.EnumerateArray().Single().GetProperty("source").GetString().Should().Be("imported");
        kept.EnumerateArray().Single().GetProperty("package").GetBoolean().Should().BeTrue("the imported file is kept as that version's");

        // 1.1 drops a role: the upgrade removes it, once agreed to.
        var lead = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", from.Owner, from.Dev), ct), ct))
            .EnumerateArray().First(r => r.GetProperty("name").GetString() == "hr-lead").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/roles/{lead}", from.Owner, from.Dev), ct)).IsSuccessStatusCode.Should().BeTrue();
        await Engine(m => m.CutAsync(hrDev, "No lead", null, from.Owner, null, ct));
        var v2 = await VersionAsync(client, from, hr.Id, "1.1", ct);
        var (_, unconfirmed) = await ImportAsync(client, to, v2, new { }, ct);
        unconfirmed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unconfirmed.Content.ReadAsStringAsync(ct)).Should().Contain("environments.errors.removalsUnconfirmed");
        (plan, import) = await ImportAsync(client, to, v2, new { confirmRemovals = true }, ct);
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));
        plan.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("key").GetString(), i.GetProperty("action").GetString()))
            .Should().BeEquivalentTo(new[] { ("hr-clerk", "unchanged") }, "an upgrade names only what it changes");
        (plan.GetProperty("solutionId").GetGuid(), plan.GetProperty("installed").GetString()).Should().Be((imported, "1.0"));
        plan.GetProperty("removed").EnumerateArray().Select(r => r.GetProperty("key").GetString()).Should().Equal("hr-lead");
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain("hr-clerk").And.NotContain("hr-lead");
        var clerk = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", to.Owner, to.Dev), ct), ct))
            .EnumerateArray().First(r => r.GetProperty("name").GetString() == "hr-clerk").GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/roles/{clerk}", to.Owner, to.Dev), ct))
            .IsSuccessStatusCode.Should().BeFalse("a managed package's items change only by its upgrades");

        // Uninstalled, it takes what it holds with it.
        var uninstall = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/solutions/{imported}/uninstall", to.Owner, to.Prod,
            new { environment = to.DevId, confirmRemovals = true }), ct);
        uninstall.StatusCode.Should().Be(HttpStatusCode.OK, await uninstall.Content.ReadAsStringAsync(ct));
        (await RolesAsync(client, to, to.Dev, ct)).Should().NotContain("hr-clerk");
        (await OwnersAsync(to.ProdId, to.DevId, ct)).Should().BeEmpty();

        // And it comes back: the branch the uninstall left is kept under a tag, and the install starts afresh.
        (plan, import) = await ImportAsync(client, to, v2, new { }, ct);
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));
        plan.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()).Should().Equal("add");
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain("hr-clerk");
        (await OwnersAsync(to.ProdId, to.DevId, ct))["roles/hr-clerk"].Should().Be(imported, "the workspace's solution is the same one");
    }

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static async Task<Guid> UploadAsync(HttpClient client, Workspace ws, CancellationToken ct)
    {
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        var req = Req(HttpMethod.Post, "/api/admin/media", ws.Owner, ws.Prod);
        req.Content = new MultipartFormDataContent { { file, "file", "cover.png" } };
        return (await JsonAsync(await client.SendAsync(req, ct), ct)).GetProperty("id").GetGuid();
    }

    [DockerFact]
    public async Task A_package_carries_the_media_its_content_names_into_another_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/content", from.Owner, from.Prod, new { patterns = "news/post" }), ct))
            .EnsureSuccessStatusCode();
        var news = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "news", "News", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, news.Id, ct));
        var blog = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", from.Owner, from.Dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct), ct)).GetProperty("id").GetGuid();
        var cover = await UploadAsync(client, from, ct);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Png));
        var post = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/content", from.Owner, from.Dev,
            new { pluginInstanceId = blog, contentType = "post", slug = "hello", data = new { title = "Hello", coverImage = cover.ToString(), body = $"<img src=\"/api/media/{cover}/large\">" } }), ct), ct))
            .GetProperty("id").GetGuid();
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{post}/publish", from.Owner, from.Dev), ct), ct);
        var newsDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, news.Id, ct));
        await Engine(m => m.CutAsync(newsDev, "News", null, from.Owner, null, ct));

        var package = await VersionAsync(client, from, news.Id, "1.0", ct);
        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(package)))
        {
            zip.Entries.Select(e => e.FullName).Should().Contain($"media/{hash}", "the file its content names goes with it");
        }

        // A workspace that keeps that content out of git would drop it: the plan says so, and nothing goes in.
        var (closed, dropped) = await ImportAsync(client, to, package, new { }, ct);
        closed.GetProperty("blockers").EnumerateArray().Select(b => (b.GetProperty("key").GetString(), b.GetProperty("detail").GetString()))
            .Should().Equal([("environments.errors.contentNotInGit", "news/post")]);
        dropped.IsSuccessStatusCode.Should().BeFalse();
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/content", to.Owner, to.Prod, new { patterns = "news/post" }), ct))
            .EnsureSuccessStatusCode();

        var (plan, import) = await ImportAsync(client, to, package, new { }, ct);
        plan.GetProperty("blockers").EnumerateArray().Should().BeEmpty();
        plan.GetProperty("mediaFiles").GetInt32().Should().Be(1);
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));

        Guid[] library;
        using (var scope = _host.Services.CreateScope())
        using (RlsScope.Tenant(to.ProdId))
        {
            var media = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Media.MediaDbContext>();
            library = await media.Assets.IgnoreQueryFilters().Where(a => a.TenantId == to.ProdId && a.Sha256 == hash).Select(a => a.Id).ToArrayAsync(ct);
        }
        library.Should().ContainSingle("the package added the file to this workspace's library");
        library[0].Should().NotBe(cover);
        var toBlog = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", to.Owner, to.Dev), ct), ct))
            .EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "news").GetProperty("id").GetGuid();
        var toPost = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content?instanceId={toBlog}&contentType=post", to.Owner, to.Dev), ct), ct))
            .GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        var detail = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/content/{toPost}", to.Owner, to.Dev), ct), ct)).GetRawText();
        detail.Should().Contain(library[0].ToString(), "the cover and the image in its body are this workspace's copy")
            .And.NotContain(cover.ToString()).And.NotContain("@media:");

        // Again, now that the library holds it: nothing more to add, and no second copy.
        var (again, _) = await ImportAsync(client, to, package, new { }, ct);
        again.GetProperty("mediaFiles").GetInt32().Should().Be(0);

        // A file under another file's hash is refused, whatever its manifest says.
        using var forged = new MemoryStream();
        forged.Write(package);
        using (var zip = new System.IO.Compression.ZipArchive(forged, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry($"media/{hash}")!.Delete();
            await using (var entry = zip.CreateEntry($"media/{hash}").Open()) await entry.WriteAsync("not the cover"u8.ToArray(), ct);
            // Its manifest rewritten to vouch for nothing: the bytes still have to be the hash they are named by.
            System.Text.Json.Nodes.JsonObject manifest;
            await using (var read = zip.GetEntry("solution.json")!.Open()) manifest = System.Text.Json.Nodes.JsonNode.Parse(read)!.AsObject();
            manifest.Remove("checksums");
            zip.GetEntry("solution.json")!.Delete();
            await using (var entry = zip.CreateEntry("solution.json").Open()) await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString()), ct);
        }
        var upload = Req(HttpMethod.Post, "/api/admin/solutions/uploads", to.Owner, to.Prod);
        upload.Content = new MultipartFormDataContent { { new ByteArrayContent(forged.ToArray()), "file", "package.zip" } };
        var uploadId = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("uploadId").GetGuid();
        var refused = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import/plan", to.Owner, to.Prod,
            new { source = new { uploadId }, environment = to.DevId }), ct);
        refused.IsSuccessStatusCode.Should().BeFalse();
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("environments.errors.packageChanged");
    }

    [DockerFact]
    public async Task A_setting_from_a_variable_is_checked_as_its_value_and_takes_each_environments_own()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var api = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "weather", "Weather", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, api.Id, ct));
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{from.DevId}/variables/WEATHER_HOST", from.Owner, from.Dev,
            new { value = "dev.weather.invalid", secret = false }), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/connections/weather", from.Owner, from.Dev, new
        {
            name = "Weather", baseUrl = "https://dev.weather.invalid/v1", authKind = "none", authName = (string?)null, secret = (string?)null,
            operations = new[] { "/forecast" }, refreshMinutes = 60,
        }), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/{from.DevId}/bindings", from.Owner, from.Dev,
            new { kind = "api-connections", key = "weather", path = "/BaseUrl", expression = "https://${{ vars.WEATHER_HOST }}/v1" }), ct)).EnsureSuccessStatusCode();
        var view = await Engine(m => m.SolutionViewAsync(from.DevEnv, api.Id, ct));
        await Engine(m => m.CutAsync(view, "Weather", null, from.Owner, null, ct));
        var package = await VersionAsync(client, from, api.Id, "1.0", ct);

        var (plan, import) = await ImportAsync(client, to, package, new { variables = new Dictionary<string, string> { ["WEATHER_HOST"] = "to.weather.invalid" } }, ct);
        plan.GetProperty("variables").EnumerateArray().Select(v => v.GetProperty("name").GetString()).Should().Equal("WEATHER_HOST");
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));
        var listed = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/connections", to.Owner, to.Dev), ct), ct);
        var connection = (listed.ValueKind == JsonValueKind.Array ? listed : listed.GetProperty("items")).EnumerateArray()
            .Single(c => c.GetProperty("slug").GetString() == "weather");
        connection.GetProperty("baseUrl").GetString().Should().Be("https://to.weather.invalid/v1", "its own environment's value");
    }

    [DockerFact]
    public async Task An_app_setting_that_does_not_fit_is_asked_for_and_the_value_given_lands_as_its_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var news = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "news", "News", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, news.Id, ct));
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", from.Owner, from.Dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct)).StatusCode.Should().Be(HttpStatusCode.Created);
        var newsDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, news.Id, ct));
        await Engine(m => m.CutAsync(newsDev, "News", null, from.Owner, null, ct));
        var v1 = await VersionAsync(client, from, news.Id, "1.0", ct);

        var form = new MultipartFormDataContent { { new ByteArrayContent(v1), "file", "package.zip" } };
        var upload = Req(HttpMethod.Post, "/api/admin/solutions/uploads", to.Owner, to.Prod);
        upload.Content = form;
        var source = new { uploadId = (await JsonAsync(await client.SendAsync(upload, ct), ct)).GetProperty("uploadId").GetGuid() };
        async Task<JsonElement> PlanAsync(string value) => await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import/plan", to.Owner, to.Prod,
            new { source, environment = to.DevId, choices = Choices(value) }), ct), ct);
        object Choices(string value) => new { settings = new Dictionary<string, Dictionary<string, string>> { ["plugins/news"] = new() { ["/postsPerPage"] = value } } };

        // A value the plugin refuses is named as a setting to give, not a blocker.
        var asked = await PlanAsync("500");
        asked.GetProperty("blockers").EnumerateArray().Should().BeEmpty();
        var app = asked.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "plugins");
        app.GetProperty("settings").EnumerateArray().Select(n => n.GetProperty("pointer").GetString()).Should().Equal("/postsPerPage");
        var refused = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/solutions/import", to.Owner, to.Prod,
            new { source, environment = to.DevId, choices = Choices("500") }), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("settingNeeded");

        // One that fits clears it, and lands as the number the plugin's settings say it is.
        var fits = await PlanAsync("20");
        fits.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "plugins")
            .TryGetProperty("settings", out var left).Should().BeTrue();
        left.ValueKind.Should().Be(JsonValueKind.Null);
        // A fresh upload: an import of the same one dedupes to the refused job.
        var (_, imported) = await ImportAsync(client, to, v1, Choices("20"), ct);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(ct));
        var listed = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", to.Owner, to.Dev), ct), ct);
        var settings = (listed.ValueKind == JsonValueKind.Array ? listed : listed.GetProperty("items")).EnumerateArray()
            .Single(a => a.GetProperty("slug").GetString() == "news").GetProperty("config").GetString();
        JsonDocument.Parse(settings!).RootElement.GetProperty("postsPerPage").GetInt32().Should().Be(20);
    }

    [DockerFact]
    public async Task What_the_workspace_may_not_have_stops_an_import_before_anything_is_written()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var news = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "news", "News", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, news.Id, ct));
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", from.Owner, from.Dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct), ct);
        var site = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", from.Owner, from.Dev,
            new { name = "Newsroom", renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/provision", from.Owner, from.Dev), ct)).EnsureSuccessStatusCode();
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, news.Id, ct), "News", null, from.Owner, null, ct));
        var package = await VersionAsync(client, from, news.Id, "1.0", ct);
        async Task RefusedAsync(string blocker, string detail)
        {
            var (plan, import) = await ImportAsync(client, to, package, new { managed = false }, ct);
            plan.GetProperty("blockers").EnumerateArray().Should().ContainSingle(b => b.GetProperty("key").GetString() == $"environments.errors.{blocker}")
                .Which.GetProperty("detail").GetString().Should().Contain(detail);
            import.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions", to.Owner, to.Dev), ct).ContinueWith(r => r.Result.Content.ReadAsStringAsync(ct), ct).Unwrap())
                .Should().NotContain("\"news\"", "nothing of it is left behind");
        }

        // A plugin its operators do not offer it.
        await SettleAsync(to.ProdId, t => t.FeaturesJson = """{"plugins.denied":["blog"]}""", ct);
        await RefusedAsync("pluginDenied", "news (blog)");
        await SettleAsync(to.ProdId, t => t.FeaturesJson = null, ct);

        // One site more than it may have.
        await SettleAsync(to.ProdId, t => t.LimitsJson = TenantLimits.Serialize(new Dictionary<string, long?> { [TenantLimits.Sites] = 0 }), ct);
        await RefusedAsync("overLimit", "allows 0 sites");
        await SettleAsync(to.ProdId, t => t.LimitsJson = null, ct);

        // The app's address held by another plugin's app: never taken over, only left out.
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", to.Owner, to.Dev,
            new { pluginId = "forms", slug = "news", name = "Newsletter", config = "{}" }), ct), ct);
        var (clash, refused) = await ImportAsync(client, to, package, new { managed = false, decisions = new Dictionary<string, string> { ["plugins/news"] = "take" } }, ct);
        var app = clash.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "plugins");
        app.GetProperty("action").GetString().Should().Be("blocked");
        app.GetProperty("choices").EnumerateArray().Select(c => c.GetString()).Should().Equal("skip");
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var (_, without) = await ImportAsync(client, to, package, new { managed = false, decisions = new Dictionary<string, string> { ["plugins/news"] = "skip" } }, ct);
        without.StatusCode.Should().Be(HttpStatusCode.OK, await without.Content.ReadAsStringAsync(ct));
        var apps = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", to.Owner, to.Dev), ct), ct);
        apps.EnumerateArray().Single(a => a.GetProperty("slug").GetString() == "news").GetProperty("pluginId").GetString().Should().Be("forms");
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/sites", to.Owner, to.Dev), ct), ct))
            .EnumerateArray().Select(x => x.GetProperty("name").GetString()).Should().Contain("Newsroom");
    }

    [DockerFact]
    public async Task A_publishers_prefix_that_is_not_its_own_here_is_said_before_the_import()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var from = await WorkspaceAsync(client, ct);
        async Task PublisherAsync(Workspace ws, string uniqueName, string prefix) =>
            await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/publishers", ws.Owner, ws.Prod, new { uniqueName, prefix }), ct), ct);
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, "hr", "HR", null, ct));
        var publisher = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/publishers", from.Owner, from.Prod,
            new { uniqueName = "acme", prefix = "acme" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/solutions/{hr.Id}/publisher", from.Owner, from.Prod, new { publisherId = publisher }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "acme-clerk", ["content:read"], ct);
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, hr.Id, ct), "Clerk", null, from.Owner, null, ct));
        var package = await VersionAsync(client, from, hr.Id, "1.0", ct);

        async Task WarnsAsync(string uniqueName, string prefix, params string[] warnings)
        {
            var to = await WorkspaceAsync(client, ct);
            await PublisherAsync(to, uniqueName, prefix);
            var (plan, import) = await ImportAsync(client, to, package, new { }, ct);
            plan.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("key").GetString()).Should().Equal(warnings);
            import.StatusCode.Should().Be(HttpStatusCode.OK, "a warning stops nothing: " + await import.Content.ReadAsStringAsync(ct));
        }
        await WarnsAsync("acme", "old", "environments.warnings.publisherPrefixDiffers");
        await WarnsAsync("ajax", "acme", "environments.warnings.prefixShared");
        await WarnsAsync("acme", "acme");
    }

    [DockerFact]
    public async Task A_workspace_at_a_limit_gets_no_more_until_it_is_raised()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        foreach (var (limit, max, url, body, says) in new (string, long, string, object, string)[]
                 {
                     (TenantLimits.Environments, 2, "/api/admin/environments", new { name = "staging" }, "allows 2 environments"),
                     (TenantLimits.Sites, 0, "/api/admin/sites", new { name = "One", renderMode = "StaticPrerender" }, "allows 0 sites"),
                     (TenantLimits.CustomDomains, 0, "/api/admin/domains", new { hostname = $"{ws.Prod}.example.com" }, "allows 0 domains"),
                     (TenantLimits.Members, 1, "/api/admin/invitations", new { email = "new@dcms.test" }, "allows 1 people"),
                 })
        {
            await SettleAsync(ws.ProdId, t => t.LimitsJson = TenantLimits.Serialize(new Dictionary<string, long?> { [limit] = max }), ct);
            var refused = await client.SendAsync(Req(HttpMethod.Post, url, ws.Owner, ws.Prod, body), ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict, url);
            (await refused.Content.ReadAsStringAsync(ct)).Should().Contain(says);
            await SettleAsync(ws.ProdId, t => t.LimitsJson = null, ct);
            var allowed = await client.SendAsync(Req(HttpMethod.Post, url, ws.Owner, ws.Prod, body), ct);
            allowed.IsSuccessStatusCode.Should().BeTrue($"{url}: {await allowed.Content.ReadAsStringAsync(ct)}");
        }
    }

    [DockerFact]
    public async Task An_environment_made_again_under_a_deleted_ones_name_starts_afresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var site = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", ws.Owner, ws.Prod, new { name = "Careers", renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/provision", ws.Owner, ws.Prod), ct)).EnsureSuccessStatusCode();
        await Engine(m => m.CutAsync(ws.ProdEnv, "Careers", null, ws.Owner, null, ct));
        async Task<TenantEnvironment> MakeAsync(bool empty)
        {
            var id = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod, new { name = "again", empty }), ct), ct)).GetProperty("id").GetGuid();
            var (target, source) = (await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, id), await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.ProdId));
            await Engine(m => empty ? m.StartEmptyAsync(target, source, ct) : m.CopyAsync(target, source, ct));
            await EnvironmentTarget.OpenAsync(_host.Services, ws.Prod);
            return await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, id);
        }
        var heads = new List<string?>();
        foreach (var empty in new[] { false, true, false })
        {
            var made = await MakeAsync(empty);
            heads.Add(made.HeadCommit);
            // Work of its own, so what is left behind is not simply behind the next one.
            await RoleAsync(client, ws, $"{ws.Prod}/again", $"only-{heads.Count}", ["content:read"], ct);
            await Engine(m => m.CutAsync(made, "Own work", null, ws.Owner, null, ct));
            (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/environments/{made.Id}", ws.Owner, ws.Prod), ct)).EnsureSuccessStatusCode();
        }
        heads.Should().OnlyHaveUniqueItems().And.NotContainNulls();
        await MakeAsync(empty: false);
        (await RolesAsync(client, ws, $"{ws.Prod}/again", ct)).Should().NotContain(r => r.StartsWith("only-"));
    }

    [DockerFact]
    public async Task A_new_environment_never_takes_a_branch_in_use_or_one_somebody_pushed()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        // Renamed, development keeps its branch: a new "development" must not write over it.
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{ws.DevId}", ws.Owner, ws.Prod, new { name = "sandbox" }), ct)).EnsureSuccessStatusCode();
        var refused = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod, new { name = "development" }), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("sandbox was called development");

        // Nor past the route's check, whoever asks.
        var renamed = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.DevId);
        var made = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", ws.Owner, ws.Prod, new { name = "other", empty = true }), ct), ct)).GetProperty("id").GetGuid();
        var other = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, made);
        other.Branch = "development";
        var production = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.ProdId);
        (await FluentActions.Awaiting(() => Engine(m => m.StartEmptyAsync(other, production, ct))).Should().ThrowAsync<EnvironmentMigrationException>())
            .Which.Key.Should().Be("environments.errors.branchTaken");

        // A branch somebody pushed carries no environment's lock.
        var repo = await Engine(m => m.RepoNameAsync(production, ct));
        string head;
        using (var scope = _host.Services.CreateScope())
        {
            await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(repo);
            head = (await git.ResolveAsync(renamed.BranchName, ct))!;
            head.Should().Be(renamed.HeadCommit);
            (await git.PushAsync("mine", head, null, ct)).Should().BeTrue();
        }
        other.Branch = "mine";
        (await FluentActions.Awaiting(() => Engine(m => m.StartEmptyAsync(other, production, ct))).Should().ThrowAsync<EnvironmentMigrationException>())
            .Which.Detail.Should().Be("mine");
    }

    [DockerFact]
    public async Task A_limit_holds_against_many_asking_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        await SettleAsync(ws.ProdId, t => t.LimitsJson = TenantLimits.Serialize(new Dictionary<string, long?>
            { [TenantLimits.Environments] = 4, [TenantLimits.Sites] = 3, [TenantLimits.CustomDomains] = 3 }), ct);
        async Task HoldsAsync(string url, int room, Func<int, object> body)
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => client.SendAsync(Req(HttpMethod.Post, url, ws.Owner, ws.Prod, body(i)), ct)));
            answers.Count(a => a.IsSuccessStatusCode).Should().Be(room, url);
            answers.Where(a => !a.IsSuccessStatusCode).Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Conflict, url);
        }
        await HoldsAsync("/api/admin/environments", 2, i => new { name = $"stage{i}", empty = true });
        await HoldsAsync("/api/admin/sites", 3, _ => new { name = "Same name", renderMode = "StaticPrerender" });
        await HoldsAsync("/api/admin/domains", 3, i => new { hostname = $"{ws.Prod}-{i}.example.com" });
        (await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/sites", ws.Owner, ws.Prod), ct), ct))
            .EnumerateArray().Select(s => s.GetProperty("environmentKey").GetString()).Should().OnlyHaveUniqueItems();
    }

    [DockerFact]
    public async Task An_invitation_sent_again_ends_the_link_sent_before()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var invitee = Guid.NewGuid();
        var first = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations", ws.Owner, ws.Prod, new { email = $"{invitee:N}@dcms.test" }), ct), ct);
        var again = await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/invitations/{first.GetProperty("invitationId").GetGuid()}/resend", ws.Owner, ws.Prod), ct), ct);
        async Task<bool> AcceptAsync(JsonElement sent) =>
            (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", invitee, body: new { token = sent.GetProperty("token").GetString() }), ct)).IsSuccessStatusCode;
        (await AcceptAsync(first)).Should().BeFalse("the old link is dead");
        (await AcceptAsync(again)).Should().BeTrue();
    }

    /// <summary>What the platform console sets on a workspace, read afresh.</summary>
    private async Task SettleAsync(Guid tenantId, Action<Tenant> set, CancellationToken ct)
    {
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        set((await db.Tenants.FindAsync([tenantId.ToString()], ct))!);
        await db.SaveChangesAsync(ct);
        _host.Services.GetRequiredService<ITenantFeatures>().Evict(tenantId);
        (_host.Services.GetRequiredService<ITenantLimits>() as TenantLimitsReader)?.Evict(tenantId);
    }

    [DockerFact]
    public async Task A_catalogue_solution_installs_and_shows_its_upgrades()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var (from, to) = (await WorkspaceAsync(client, ct), await WorkspaceAsync(client, ct));
        var name = "cat" + Guid.NewGuid().ToString("N")[..6];
        var hr = await Engine(m => m.CreateSolutionAsync(from.DevEnv, name, "Catalogued", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, hr.Id, ct));
        await RoleAsync(client, from, from.Dev, "auditor", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(from.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Auditor", null, from.Owner, null, ct));

        using var scope = _host.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<SolutionCatalog>();
        var package = await VersionAsync(client, from, hr.Id, "2.0", ct);
        await using (var zip = new MemoryStream(package)) (await catalog.PublishAsync(zip, ct)).Version.Should().Be("2.0");
        await using (var again = new MemoryStream(package))
        {
            var twice = () => catalog.PublishAsync(again, ct);
            await twice.Should().ThrowAsync<EnvironmentMigrationException>();
        }

        var offers = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions/catalog", to.Owner, to.Dev), ct), ct);
        offers.EnumerateArray().Single(o => o.GetProperty("latest").GetProperty("uniqueName").GetString() == name)
            .GetProperty("installed").ValueKind.Should().Be(JsonValueKind.Null);

        var (_, import) = await ImportAsync(client, to, new { catalogName = name, catalogVersion = "2.0" }, new { }, ct);
        import.StatusCode.Should().Be(HttpStatusCode.OK, await import.Content.ReadAsStringAsync(ct));
        (await RolesAsync(client, to, to.Dev, ct)).Should().Contain("auditor");
        offers = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/solutions/catalog", to.Owner, to.Dev), ct), ct);
        offers.EnumerateArray().Single(o => o.GetProperty("latest").GetProperty("uniqueName").GetString() == name)
            .GetProperty("installed").GetString().Should().Be("2.0");
        (await catalog.DeleteAsync(name, "2.0", ct)).Should().BeTrue();

        // Part 2: a kept version is published as it is, by a platform job, notes and all.
        await RoleAsync(client, from, from.Dev, "auditor-lead", ["content:read"], ct);
        await Engine(m => m.CutAsync(hrDev, "Lead", null, from.Owner, null, ct));
        var v21 = await VersionAsync(client, from, hr.Id, "2.1", ct);
        var jobs = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Jobs.IJobQueue>();
        var job = await jobs.EnqueueAsync(new Dcms.Shared.Jobs.JobSpec(SolutionJobKinds.CatalogPublish, null,
            new SolutionCatalogPublishPayload(from.ProdId, hr.Id, "2.1"), "jobs.kinds.solutionsCatalogPublish.title"), ct);
        await Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, job.Id, ct);
        (await catalog.ListAsync(ct)).Single(e => e.UniqueName == name).Notes.Should().Be("Release 2.1");

        // A package changed after it was made is refused: its manifest vouches for each bundle.
        using var tampered = new MemoryStream();
        tampered.Write(v21);
        using (var zip = new System.IO.Compression.ZipArchive(tampered, System.IO.Compression.ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("config.bundle")!;
            byte[] bytes;
            using (var read = new MemoryStream()) { await using (var e = entry.Open()) await e.CopyToAsync(read, ct); bytes = read.ToArray(); }
            bytes[^1] ^= 0xff;
            entry.Delete();
            await using (var w = zip.CreateEntry("config.bundle").Open()) await w.WriteAsync(bytes, ct);
        }
        tampered.Position = 0;
        var refused = async () => await (await scope.ServiceProvider.GetRequiredService<SolutionPackages>().OpenAsync(tampered, ct)).DisposeAsync();
        (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.packageChanged");
        (await catalog.DeleteAsync(name, "2.1", ct)).Should().BeTrue();
    }

    [DockerFact]
    public async Task A_new_workspace_starts_with_the_catalogue_solutions_picked_for_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var from = await WorkspaceAsync(client, ct);
        var name = "cat" + Guid.NewGuid().ToString("N")[..6];
        var starter = await Engine(m => m.CreateSolutionAsync(from.DevEnv, name, "Starter", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, starter.Id, ct));
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/environments/{from.DevId}/variables/COMPANY", from.Owner, from.Dev,
            new { value = "Acme", secret = false }), ct)).EnsureSuccessStatusCode();
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", from.Owner, from.Dev,
            new { pluginId = "blog", slug = "news", name = "News for ${{ vars.COMPANY }}", config = "{}" }), ct), ct);
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/solutions/{starter.Id}", from.Owner, from.Prod,
            new { variables = new Dictionary<string, object> { ["COMPANY"] = new { description = "Shown to readers", @default = "Your company" } } }), ct)).EnsureSuccessStatusCode();
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, starter.Id, ct), "News", null, from.Owner, null, ct));
        using var scope = _host.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<SolutionCatalog>();
        await using (var zip = new MemoryStream(await VersionAsync(client, from, starter.Id, "1.0", ct))) await catalog.PublishAsync(zip, ct);
        // The same with no default: it needs a person.
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/solutions/{starter.Id}", from.Owner, from.Prod,
            new { variables = new Dictionary<string, object>() }), ct)).EnsureSuccessStatusCode();
        var asks = await Engine(m => m.CreateSolutionAsync(from.DevEnv, $"{name}-asks", "Asks", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(from.DevEnv, asks.Id, ct));
        await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", from.Owner, from.Dev,
            new { pluginId = "blog", slug = "press", name = "Press of ${{ vars.COMPANY }}", config = "{}" }), ct), ct);
        await Engine(async m => await m.CutAsync(await m.SolutionViewAsync(from.DevEnv, asks.Id, ct), "Press", null, from.Owner, null, ct));
        await using (var zip = new MemoryStream(await VersionAsync(client, from, asks.Id, "1.0", ct))) await catalog.PublishAsync(zip, ct);

        var slug = "new-" + Guid.NewGuid().ToString("N")[..8];
        var made = await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Tenancy.TenantProvisioning>()
            .CreateTenantAsync(slug, slug, from.Owner, $"{from.Owner:N}@dcms.test", ct, solutions: [new CatalogPick($"{name}-asks", "1.0"), new CatalogPick(name, "1.0")]);
        Guid jobId;
        using (RlsScope.Platform())
        {
            jobId = await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Jobs.JobsDbContext>().Jobs.IgnoreQueryFilters()
                .Where(j => j.TenantId == made.TenantId && j.Kind == EnvironmentJobKinds.GitConvert).Select(j => j.Id).SingleAsync(ct);
        }
        // One that needs a person is named, and the rest still go in.
        var run = () => Dcms.IntegrationTests.Jobs.QueuedJobs.RunAsync(_host.Services, jobId, ct);
        (await run.Should().ThrowAsync<Dcms.Shared.Jobs.JobFailedException>()).Which.ToString().Should().Contain($"{name}-asks 1.0: COMPANY");
        var apps = await JsonAsync(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/plugins/instances", from.Owner, slug), ct), ct);
        apps.EnumerateArray().Single(a => a.GetProperty("slug").GetString() == "news").GetProperty("name").GetString()
            .Should().Be("News for Your company", "nobody is there to give a value: the makers' default is taken");
        apps.EnumerateArray().Should().NotContain(a => a.GetProperty("slug").GetString() == "press");
        (await catalog.DeleteAsync(name, "1.0", ct)).Should().BeTrue();
        (await catalog.DeleteAsync($"{name}-asks", "1.0", ct)).Should().BeTrue();
    }

    [DockerFact]
    public async Task What_a_publishers_solution_adds_starts_with_its_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        var publisher = (await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/publishers", ws.Owner, ws.Prod,
            new { uniqueName = "acme", prefix = "acme" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/solutions/{hr.Id}/publisher", ws.Owner, ws.Prod, new { publisherId = publisher }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        await RoleAsync(client, ws, ws.Dev, "clerk", ["content:read"], ct);

        var devEnv = await EnvironmentTarget.LoadAsync(_host.Services, ws.ProdId, ws.DevId);
        var hrDev = await Engine(m => m.SolutionViewAsync(devEnv, hr.Id, ct));
        var bare = () => Engine(m => m.CutAsync(hrDev, "Clerk", null, ws.Owner, null, ct));
        (await bare.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Detail.Should().Be("acme-clerk");

        await RoleAsync(client, ws, ws.Dev, "acme-clerk", ["content:read"], ct);
        (await Engine(m => m.CutAsync(hrDev, "Clerk", null, ws.Owner, null, ct, only: ["roles/acme-clerk"]))).Should().NotBeNull();

        // Part 2: a commit pushed from outside is held to the prefix too, when a deployment takes it;
        // the platform's own commits on the branch are not checked again.
        var head = (await Engine(m => m.SolutionViewAsync(devEnv, hr.Id, ct))).HeadCommit!;
        async Task<string> PushRoleAsync(string branch, string key)
        {
            using var scope = _host.Services.CreateScope();
            await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!);
            var files = new Dictionary<string, byte[]>(await git.ReadTreeAsync(head, ct));
            var template = System.Text.Json.Nodes.JsonNode.Parse(files.First(f => System.Text.Encoding.UTF8.GetString(f.Value).Contains("\"acme-clerk\"")).Value)!;
            template["id"] = Guid.NewGuid().ToString("D");
            template["key"] = key;
            files[$"roles/{key}.json"] = System.Text.Encoding.UTF8.GetBytes(template.ToJsonString());
            var sha = await git.CommitAsync(files, [head], $"Add {key}", ("Someone", "someone@example.test"), ("Someone", "someone@example.test"), ct);
            (await git.PushAsync(branch, sha, null, ct)).Should().BeTrue();
            return sha;
        }
        await PushRoleAsync("feature/bare", "lead");
        await PushRoleAsync("feature/named", "acme-lead");
        var takes = await Engine(m => m.SolutionViewAsync(devEnv, hr.Id, ct));
        takes.BranchSources = "feature/*";
        var refused = async () => await Engine(m => m.BranchSourceAsync(takes, "feature/bare", ct));
        (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Should().Match<EnvironmentMigrationException>(e =>
            e.Key == "environments.errors.prefixRequired" && e.Detail == "acme-lead");
        (await Engine(m => m.BranchSourceAsync(takes, "feature/named", ct))).HeadCommit.Should().NotBeNull();
    }

    [DockerFact]
    public async Task A_working_tree_is_checked_as_a_push_and_shows_what_it_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host);
        var ws = await WorkspaceAsync(client, ct);
        var hr = await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        await Engine(m => m.SetPreferredSolutionAsync(ws.DevEnv, hr.Id, ct));
        await RoleAsync(client, ws, ws.Dev, "clerk", ["content:read"], ct);
        var hrDev = await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct));
        await Engine(m => m.CutAsync(hrDev, "Clerk", null, ws.Owner, null, ct));
        var head = (await Engine(m => m.SolutionViewAsync(ws.DevEnv, hr.Id, ct))).HeadCommit!;
        Dictionary<string, byte[]> files;
        using (var scope = _host.Services.CreateScope())
        await using (var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hr.RepoFullName!))
        {
            files = new Dictionary<string, byte[]>(await git.ReadTreeAsync(head, ct));
        }
        async Task<JsonElement> CheckAsync(Dictionary<string, byte[]> tree) => await JsonAsync(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/config/check", ws.Owner, ws.Dev,
            new { files = tree.ToDictionary(f => f.Key, f => Convert.ToBase64String(f.Value)), solution = hr.Id }), ct), ct);

        var role = System.Text.Json.Nodes.JsonNode.Parse(files.First(f => System.Text.Encoding.UTF8.GetString(f.Value).Contains("\"clerk\"")).Value)!;
        role["id"] = Guid.NewGuid().ToString("D");
        role["key"] = "lead";
        var edited = new Dictionary<string, byte[]>(files) { ["roles/lead.json"] = System.Text.Encoding.UTF8.GetBytes(role.ToJsonString()) };
        var ok = await CheckAsync(edited);
        ok.GetProperty("valid").GetBoolean().Should().BeTrue(ok.ToString());
        ok.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetString()).Should().Equal("roles/lead");

        edited["roles/broken.json"] = "{ not json"u8.ToArray();
        var broken = await CheckAsync(edited);
        broken.GetProperty("valid").GetBoolean().Should().BeFalse();
        broken.GetProperty("problems").EnumerateArray().Should().ContainSingle(p => p.GetString()!.Contains("roles/broken.json"));

        // A kind's own rules (IEnvironmentConfigKind.Validate): a connection apply would refuse is a problem here.
        edited.Remove("roles/broken.json");
        edited["api-connections/crm.json"] = System.Text.Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject
        {
            ["kind"] = "api-connections", ["id"] = Guid.NewGuid().ToString("D"), ["key"] = "crm",
            ["spec"] = new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = "CRM", ["baseUrl"] = "ftp://crm.example.test", ["authKind"] = "none", ["authName"] = null,
                ["operations"] = new System.Text.Json.Nodes.JsonArray(), ["refreshMinutes"] = 60,
            },
        }.ToJsonString());
        var invalid = await CheckAsync(edited);
        invalid.GetProperty("problems").EnumerateArray().Should().Contain(p => p.GetString()!.StartsWith("api-connections/crm: "), invalid.ToString());
    }

    [DockerFact]
    public async Task A_solution_name_is_checked_against_the_workspace_and_its_repositories()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = await WorkspaceAsync(Dcms.IntegrationTests.Jobs.QueuedJobs.Client(_host), ct);
        foreach (var bad in new[] { "main", "configuration", "Has Space", "x" })
        {
            var refused = async () => await Engine(m => m.CreateSolutionAsync(ws.DevEnv, bad, bad, null, ct));
            (await refused.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.badSolutionName");
        }
        await Engine(m => m.CreateSolutionAsync(ws.DevEnv, "hr", "HR", null, ct));
        var again = async () => await Engine(m => m.CreateSolutionAsync(ws.ProdEnv, "hr", "HR", null, ct));
        (await again.Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.solutionNameTaken");
    }
}
