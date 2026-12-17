extern alias AdminApiApp;

using System.Net.Http.Json;
using System.Text.Json;
using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Environments;

/// <summary>
/// ADR 0048: each service line (lane) has its own configuration repository. A workspace whose lanes
/// shared one is split, history and all; a lane's repository follows its renames; a stage copied
/// from another lane starts its own history.
/// </summary>
[Collection(AdminApiCollection.Name)]
public sealed class LaneRepoTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();
    private TestForgejo? _forgejo;

    public async ValueTask InitializeAsync()
    {
        if (DockerFactAttribute.Available) _forgejo = await TestForgejo.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_forgejo is not null) await _forgejo.DisposeAsync();
    }

    private WebApplicationFactory<AdminApiApp::Program> Host() => fixture.Factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Forgejo:BaseUrl", _forgejo!.BaseUrl);
        builder.UseSetting("Forgejo:Token", _forgejo.Token);
        builder.UseSetting("Forgejo:WebhookUrl", "http://127.0.0.1:9/hook");
        builder.UseSetting("Forgejo:WebhookSecret", "test-webhook-secret");
    });

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string? tenant = null, object? body = null, string roles = "")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (tenant is not null) EnvironmentTarget.Apply(req, tenant);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage res, CancellationToken ct)
    {
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
        return await res.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    [DockerFact]
    public async Task Code_in_a_repository_that_is_gone_is_compared_by_id_not_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        using var scope = host.Services.CreateScope();
        // test1, 2026-12-17: a site repository deleted under it turned every deploy review into a 500.
        (await CodeContent.TreeAsync(scope.ServiceProvider.GetRequiredService<ConfigRepository>(),
            [$"tenant-gone-{Guid.NewGuid():N}"[..30] + "/site", "nobody/nothing"], "0123456789abcdef0123456789abcdef01234567", ct)).Should().BeNull();
    }

    [DockerFact]
    public async Task A_service_lane_moves_into_its_own_repository_and_its_repository_follows_its_name()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "lanerepo-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        async Task Engine(Func<EnvironmentMigrator, Task> act)
        {
            using var scope = host.Services.CreateScope();
            await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
        }
        var prod = await EnvironmentTarget.LoadAsync(host.Services, tenantId, tenantId);
        async Task<Guid> Add(string name, Guid? lane)
        {
            var id = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name, lane }), ct), ct))
                .GetProperty("id").GetGuid();
            await Engine(async m => await m.CopyAsync(await EnvironmentTarget.LoadAsync(host.Services, tenantId, id), prod, ct));
            return id;
        }
        var dev = await Add("development", null);
        var hr = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/lanes", owner, slug, new { name = "HR Service" }), ct), ct))
            .GetProperty("id").GetGuid();
        var hrLive = await Add("hr-live", hr);
        await EnvironmentTarget.OpenAsync(host.Services, slug);

        // Converted the old way first: every lane's branches in one repository, still "default".
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        (Tenant Tenant, List<EnvironmentLane> Lanes, List<TenantEnvironment> Envs) Read()
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            using var rls = RlsScope.Tenant(tenantId);
            return (db.Tenants.AsNoTracking().First(t => t.Id == tenantId.ToString()),
                [.. db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking().Where(l => l.TenantId == tenantId)],
                [.. db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == tenantId)]);
        }
        var before = Read();
        before.Tenant.ConfigRepoFullName.Should().EndWith("/default");
        before.Tenant.LaneReposAt.Should().BeNull();

        // The owner has a git account: a lane's new repository opens to them at once (not at the hourly sweep).
        var login = $"own{slug[^8..]}";
        await _forgejo!.CreateUserAsync(login, $"{owner:N}@dcms.test");

        // The split: the main lane's repository takes its name, HR's branches move, commits unchanged.
        async Task<bool> Split()
        {
            using var scope = host.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<LaneRepoConversion>().ConvertAsync(tenantId, ct);
        }
        (await Split()).Should().BeTrue();
        var after = Read();
        after.Tenant.LaneReposAt.Should().NotBeNull();
        after.Tenant.ConfigRepoFullName.Should().EndWith("/main");
        var hrRepo = after.Lanes.Single(l => l.Id == hr).RepoFullName;
        hrRepo.Should().EndWith("/hr-service");
        var live = after.Envs.Single(e => e.Id == hrLive);
        var development = after.Envs.Single(e => e.Id == dev);
        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            await using var lane = repository.Open(hrRepo!);
            (await lane.ResolveAsync(live.BranchName, ct)).Should().Be(live.HeadCommit);
            await using var main = repository.Open(after.Tenant.ConfigRepoFullName!);
            (await main.ResolveAsync(live.BranchName, ct)).Should().BeNull("HR's branch left the main lane's repository");
            (await main.ResolveAsync(development.BranchName, ct)).Should().Be(development.HeadCommit);
        }
        (await _forgejo.GetJsonAsync($"/api/v1/repos/{hrRepo}/collaborators")).EnumerateArray()
            .Select(c => c.GetProperty("login").GetString()).Should().Contain(login, "the owner may commit, so they may clone the new lane's repository");
        (await Split()).Should().BeFalse("it runs once");

        // A new HR stage copied from production (another lane, another repository) starts its own history.
        var hrDev = await Add("hr-dev", hr);
        var copied = Read().Envs.Single(e => e.Id == hrDev);
        using (var scope = host.Services.CreateScope())
        {
            await using var lane = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(hrRepo!);
            (await lane.LogAsync(copied.HeadCommit!, ct, max: 1)).Single().Parents.Should().BeEmpty();
        }

        // Renaming the lane renames its repository; renaming the main lane renames the main one.
        await Json(await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/lanes/{hr}", owner, slug, new { name = "People" }), ct), ct);
        await Json(await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/lanes/{tenantId}", owner, slug, new { name = "Website" }), ct), ct);
        var renamed = Read();
        renamed.Lanes.Single(l => l.Id == hr).RepoFullName.Should().EndWith("/people");
        renamed.Tenant.ConfigRepoFullName.Should().EndWith("/website");
        renamed.Lanes.Single(l => l.Id == tenantId).RepoFullName.Should().Be(renamed.Tenant.ConfigRepoFullName);

        // Each lane's clone address is listed.
        var git = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/git/convert", owner, slug), ct), ct);
        git.GetProperty("lanes").EnumerateArray().Select(l => l.GetProperty("repository").GetString())
            .Should().BeEquivalentTo([renamed.Tenant.ConfigRepoFullName, renamed.Lanes.Single(l => l.Id == hr).RepoFullName]);
    }

    [DockerFact]
    public async Task Enabling_environments_names_the_line_and_its_repository_and_lists_environments_in_the_menu()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "laneon-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        async Task<List<string?>> Menu() =>
            [.. (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/navigation", owner, slug), ct), ct))
                .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("to").GetString())];
        (await Menu()).Should().Contain("/solutions").And.NotContain("/environments");

        var enabled = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/enable", owner, slug, new { name = "Website" }), ct), ct);
        enabled.GetProperty("repository").GetString().Should().EndWith("/website");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            using var rls = RlsScope.Tenant(tenantId);
            db.Tenants.AsNoTracking().First(t => t.Id == tenantId.ToString()).ConfigRepoFullName.Should().EndWith("/website");
            db.EnvironmentLanes.IgnoreTenantFilter().AsNoTracking().First(l => l.Id == tenantId).Name.Should().Be("Website");
        }

        // Its first stage, as any other; then Environments is in the menu, and enabling again is refused.
        var stage = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development", empty = true }), ct), ct))
            .GetProperty("id").GetGuid();
        stage.Should().NotBeEmpty();
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await Menu()).Should().Contain("/environments");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/enable", owner, slug, new { name = "Again" }), ct))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
    }
}
