extern alias AdminApiApp;
extern alias JobsWorkerApp;

using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Environments;
using JobsWorkerApp::Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments;
using Dcms.AdminApi.Environments.Config;
using Dcms.IntegrationTests.Tenancy;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Dcms.AdminApi.Tenancy;

namespace Dcms.IntegrationTests.Environments;

/// <summary>
/// ADR 0044 GC1.3: a workspace's configuration moves into its configuration repository with
/// history laid so that git finds exactly what the migrations had pending, environment by
/// environment, and every branch's head is that environment's configuration.
/// </summary>
[Collection(AdminApiCollection.Name)]
public sealed class GitConversionTests(AdminApiFixture fixture) : IAsyncLifetime
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();
    private const string WebhookSecret = "test-webhook-secret";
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
        builder.UseSetting("Forgejo:WebhookSecret", WebhookSecret);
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
    public async Task Git_finds_what_the_migrations_had_pending_and_each_branch_is_its_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "gitconv-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        TenantEnvironment prod = null!;
        async Task<TenantEnvironment> Add(string name)
        {
            var id = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name }), ct), ct))
                .GetProperty("id").GetGuid();
            var env = await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
            await Engine(m => m.CopyAsync(env, prod, ct));
            return await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        }
        async Task Engine(Func<EnvironmentMigrator, Task> act)
        {
            using var scope = host.Services.CreateScope();
            await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
        }
        async Task Role(string tenant, string name) =>
            (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, tenant, new { name, permissions = new[] { "content:read" } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        async Task<Guid> Cut(string tenant, string name) =>
            (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, tenant, new { name }), ct), ct))
            .GetProperty("migrationId").GetGuid();

        prod = await EnvironmentTarget.LoadAsync(host.Services, tenantId, tenantId);
        var dev = await Add("development");
        var staging = await Add("staging");
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        // development → staging → production.
        foreach (var (id, from) in new[] { (dev.Id, Array.Empty<Guid>()), (staging.Id, [dev.Id]), (tenantId, [staging.Id]) })
        {
            (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{id}", owner, slug, new { promotesFrom = from }), ct))
                .IsSuccessStatusCode.Should().BeTrue();
        }
        (prod, staging, dev) = (await EnvironmentTarget.LoadAsync(host.Services, tenantId, tenantId),
            await EnvironmentTarget.LoadAsync(host.Services, tenantId, staging.Id), await EnvironmentTarget.LoadAsync(host.Services, tenantId, dev.Id));
        staging.PromotesFrom.Should().Equal(dev.Id);
        prod.PromotesFrom.Should().Equal(staging.Id);

        // Deployments run in git only (GC2.6): the workspace moves there first, and its history is
        // made there. Converting it again from the start (below) must find the same in that history.
        var plan = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/git/convert", owner, slug), ct), ct);
        plan.GetProperty("blockers").EnumerateArray().Should().BeEmpty();

        bool converted = false;
        using (var scope = host.Services.CreateScope())
        {
            converted = await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }
        converted.Should().BeTrue();

        // Alpha has reached staging and waits for production; Beta waits for staging.
        await Role($"{slug}/development", "Alpha");
        var alpha = await Cut($"{slug}/development", "Alpha");
        await Engine(m => m.ApplyAsync(staging, dev, alpha, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct));
        await Role($"{slug}/development", "Beta");
        await Cut($"{slug}/development", "Beta");
        // Gamma is staging's own: staging's configuration now differs from development's in more than
        // what development has pending, as code pointers always do.
        await Role($"{slug}/staging", "Gamma");
        await Cut($"{slug}/staging", "Gamma");

        using var check = host.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<TenancyDbContext>();
        Tenant tenant;
        List<TenantEnvironment> envs;
        using (RlsScope.Tenant(tenantId))
        {
            tenant = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            envs = await db.Environments.IgnoreTenantFilter().AsNoTracking().Where(e => e.TenantId == tenantId).ToListAsync(ct);
        }
        tenant.GitConfigAt.Should().NotBeNull();
        tenant.ConfigRepoFullName.Should().EndWith("/default");
        envs.Should().OnlyContain(e => e.HeadCommit != null && e.Branch == e.Name);

        var repository = check.ServiceProvider.GetRequiredService<ConfigRepository>();
        await using var git = repository.Open(tenant.ConfigRepoFullName!);
        var files = new ConfigTree(check.ServiceProvider.GetServices<IEnvironmentConfigKind>());
        async Task<Dictionary<string, Dictionary<string, EnvironmentConfigItem>>> At(string commit)
        {
            var read = files.Decode(await git.ReadTreeAsync(commit, ct));
            read.Errors.Should().BeEmpty();
            return read.Items;
        }
        async Task<string[]> Pending(string source, string target)
        {
            var @base = await git.MergeBaseAsync(source, target, ct);
            @base.Should().NotBeNull($"{source} and {target} share history");
            var (from, to) = (await At(@base!), await At(source));
            return EnvironmentMigrator.Diff(
                from.ToDictionary(k => k.Key, k => k.Value.ToDictionary(i => i.Key, i => i.Value.Value)), to).Select(c => c.Id).ToArray();
        }

        (await Pending("development", "staging")).Should().Equal("roles/Beta");
        (await Pending("staging", "production")).Should().BeEquivalentTo(["roles/Alpha", "roles/Gamma"]);
        // And as the engine offers it, commit by commit: nothing but those, each once -- not a detour
        // through development's state on the way.
        async Task<string[]> Offered(Guid targetId, Guid sourceId)
        {
            using var scope = host.Services.CreateScope();
            var pending = await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().PendingAsync(
                await EnvironmentTarget.LoadAsync(host.Services, tenantId, targetId), await EnvironmentTarget.LoadAsync(host.Services, tenantId, sourceId), ct);
            return [.. pending.SelectMany(p => p.Changes).Select(c => c.Change.Id)];
        }
        (await Offered(staging.Id, dev.Id)).Should().Equal("roles/Beta");
        (await Offered(tenantId, staging.Id)).Should().BeEquivalentTo(["roles/Alpha", "roles/Gamma"]);
        foreach (var e in envs)
        {
            (await git.ResolveAsync(e.Name, ct)).Should().Be(e.HeadCommit);
            var roles = (await At(e.HeadCommit!))["roles"].Keys;
            if (e.Name == "development") roles.Should().Contain(["Alpha", "Beta"]);
            if (e.Name == "staging") roles.Should().Contain(["Alpha", "Gamma"]).And.NotContain("Beta");
            if (e.IsProduction) roles.Should().NotContain(["Alpha", "Beta"]);
        }

        // Done once: a second run changes nothing.
        using (var again = host.Services.CreateScope())
        {
            (await again.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, again.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeFalse();
        }

        // Converted again from the start (what repairing a conversion takes): the protected branches
        // move to the new history, which only the platform's own account may do.
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var reset = conn.CreateCommand();
            reset.CommandText = """
                UPDATE tenancy.tenants SET "GitConfigAt" = NULL WHERE "Id" = @t;
                UPDATE tenancy.environments SET "HeadCommit" = NULL, "ForkCommit" = NULL WHERE "TenantId" = @u;
                UPDATE tenancy.environment_baselines SET "CommitSha" = NULL WHERE "TenantId" = @u;
                """;
            reset.Parameters.AddWithValue("t", tenantId.ToString());
            reset.Parameters.AddWithValue("u", tenantId);
            await reset.ExecuteNonQueryAsync(ct);
        }
        using (var again = host.Services.CreateScope())
        {
            (await again.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, again.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        (await Offered(tenantId, staging.Id)).Should().BeEquivalentTo(["roles/Alpha", "roles/Gamma"]);
        using (var http = new HttpClient { BaseAddress = new Uri(_forgejo!.BaseUrl) })
        {
            http.DefaultRequestHeaders.Add("Authorization", $"token {_forgejo.Token}");
            (await http.GetFromJsonAsync<JsonElement>($"/api/v1/repos/{tenant.ConfigRepoFullName}/branch_protections", ct))
                .EnumerateArray().Select(p => p.GetProperty("rule_name").GetString())
                .Should().Contain(["development", "staging", "production"], "protected again once moved");
        }
    }

    /// <summary>
    /// GC1.4 - GC2.5: once converted, a cut is a commit, git says what is pending, a deployment is a
    /// merge (what was left out stays out downstream), a rollback a commit back, a withdrawal a reset,
    /// and a new environment its own branch.
    /// </summary>
    [DockerFact]
    public async Task After_conversion_cuts_deployments_rollbacks_and_new_environments_are_git()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "gitflow-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        async Task<T> Engine<T>(Func<EnvironmentMigrator, Task<T>> act)
        {
            using var scope = host.Services.CreateScope();
            return await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
        }
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        var prod = await Env(tenantId);
        async Task<TenantEnvironment> Add(string name)
        {
            var id = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name }), ct), ct))
                .GetProperty("id").GetGuid();
            await Engine(async m => { await m.CopyAsync(await Env(id), prod, ct); return true; });
            return await Env(id);
        }
        var dev = await Add("development");
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{tenantId}", owner, slug, new { promotesFrom = new[] { dev.Id } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        using (var s = host.Services.CreateScope())
        {
            await s.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, s.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }
        (dev, prod) = (await Env(dev.Id), await Env(tenantId));
        dev.HeadCommit.Should().NotBeNull();

        async Task Role(string tenant, string name) =>
            (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, tenant, new { name, permissions = new[] { "content:read" } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        async Task<JsonElement> Cut(string name) =>
            await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, $"{slug}/development", new { name }), ct), ct);
        async Task<List<JsonElement>> Pending() =>
            (await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/pending?from={dev.Id}", owner, slug), ct), ct))
            .EnumerateArray().ToList();
        var applier = new EnvironmentApplier(owner, false);

        // A cut is a commit on development's branch.
        await Role($"{slug}/development", "Writers");
        await Role($"{slug}/development", "Readers");
        var cut = await Cut("Two roles");
        dev = await Env(dev.Id);
        cut.GetProperty("commit").GetString().Should().Be(dev.HeadCommit);
        var pending = await Pending();
        pending.Should().ContainSingle().Which.GetProperty("migration").GetProperty("migrationId").GetGuid().Should().Be(cut.GetProperty("migrationId").GetGuid());

        // Deployed leaving Readers out: production's branch merges it, and Readers is not offered again.
        var upTo = cut.GetProperty("migrationId").GetGuid();
        await Engine(m => m.ApplyAsync(prod, dev, upTo, new Dictionary<string, string> { [$"{upTo}/roles/Readers"] = "skip" }, applier, ct));
        prod = await Env(tenantId);
        (await Pending()).Should().BeEmpty("the merge took the commit, and what it left out stays out");
        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            Tenant tenant;
            using (RlsScope.Tenant(tenantId))
                tenant = await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId.ToString(), ct);
            await using var git = repository.Open(tenant.ConfigRepoFullName!);
            (await git.ResolveAsync("production", ct)).Should().Be(prod.HeadCommit);
            var merge = (await git.LogAsync(prod.HeadCommit!, ct, max: 1)).Single();
            merge.Parents.Should().HaveCount(2).And.Contain(dev.HeadCommit!);
            var roles = new ConfigTree(scope.ServiceProvider.GetServices<IEnvironmentConfigKind>())
                .Decode(await git.ReadTreeAsync(prod.HeadCommit!, ct)).Items["roles"].Keys;
            roles.Should().Contain("Writers").And.NotContain("Readers");
        }

        // Rolled back: a commit takes production back.
        var before = prod.HeadCommit;
        await Engine(m => m.RollbackAsync(prod, upTo, new Dictionary<string, string>(), applier, ct));
        prod = await Env(tenantId);
        prod.HeadCommit.Should().NotBe(before);
        (await Pending()).Should().ContainSingle("what was rolled back is offered again")
            .Which.GetProperty("migration").GetProperty("migrationId").GetGuid().Should().Be(upTo);

        // A cut nobody deployed is withdrawn by moving the branch back.
        await Role($"{slug}/development", "Editors");
        var second = await Cut("Editors");
        var head = (await Env(dev.Id)).HeadCommit;
        var withdrawn = await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/migrations/{second.GetProperty("migrationId").GetGuid()}/withdraw",
            owner, $"{slug}/development"), ct);
        withdrawn.IsSuccessStatusCode.Should().BeTrue(await withdrawn.Content.ReadAsStringAsync(ct));
        // A new commit holding the tree from before it; neither is offered downstream.
        (await Env(dev.Id)).HeadCommit.Should().NotBe(head);
        (await Pending()).Select(p => p.GetProperty("migration").GetProperty("migrationId").GetGuid()).Should()
            .Equal([upTo], "a withdrawn cut is not offered, nor its withdrawal; the rolled-back one still is");

        // A new environment, copied from one held in git, gets its own branch from there.
        var staging = await Add("staging");
        staging.HeadCommit.Should().NotBeNull();
        staging.Branch.Should().Be("staging");
    }

    /// <summary>
    /// GC3.5: a site's per-environment repositories become production's, renamed readable;
    /// development's live code is its env/development branch there, the old repository archived,
    /// and what every environment exports -- its live commit -- does not change.
    /// </summary>
    [DockerFact]
    public async Task A_sites_repositories_become_one_shared_by_every_environment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "unify-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        var prod = await Env(tenantId);
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), prod, ct);
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{tenantId}", owner, slug, new { promotesFrom = new[] { devId } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        // Deployments run in git only (GC2.6).
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        var dev = await Env(devId);

        var created = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", owner, $"{slug}/development",
            new { name = "Marketing", renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{created}/git/provision", owner, $"{slug}/development"), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        var cut = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, $"{slug}/development",
            new { name = "Marketing" }), ct), ct)).GetProperty("migrationId").GetGuid();
        async Task<T> Engine<T>(Func<EnvironmentMigrator, Task<T>> act)
        {
            using var scope = host.Services.CreateScope();
            return await act(scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>());
        }
        await Engine(m => m.ApplyAsync(prod, dev, cut, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct));

        async Task<List<Dcms.Shared.Data.Sites.Site>> Sites()
        {
            using var scope = host.Services.CreateScope();
            using var rls = RlsScope.Platform();
            return await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>().Sites.IgnoreQueryFilters()
                .AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(ct);
        }
        async Task<string> Exported(TenantEnvironment e) =>
            (await Engine(m => m.ExportAsync(e, ct)))["sites"].Values.Single().Value.GetRawText();
        // Named as repositories were before a site's took its name: site-<id>, one per environment.
        foreach (var row in await Sites())
        {
            var repoName = row.GitRepoFullName!;
            var (org, name) = (repoName[..repoName.IndexOf('/')], repoName[(repoName.IndexOf('/') + 1)..]);
            using (var scope = host.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>().RenameRepoAsync(org, name, $"site-{row.Id}", ct);
            }
            await using var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
            await conn.OpenAsync(ct);
            await using var old = conn.CreateCommand();
            old.CommandText = """UPDATE sites.sites SET "GitRepoFullName" = @repo WHERE "Id" = @id""";
            old.Parameters.AddWithValue("repo", $"{org}/site-{row.Id}");
            old.Parameters.AddWithValue("id", row.Id);
            await old.ExecuteNonQueryAsync(ct);
        }
        var before = (Dev: await Exported(dev), Prod: await Exported(prod));
        var rows = await Sites();
        rows.Select(x => x.GitRepoFullName).Distinct().Should().HaveCount(2, "each environment has its own repository so far");
        var devRepo = rows.Single(x => x.EnvironmentId == devId).GitRepoFullName!;

        // As a run that renamed production's repository and stopped before the rows followed would
        // leave it: renamed in Forgejo, the old name in the rows.
        var prodRepo = rows.Single(x => x.EnvironmentId == tenantId).GitRepoFullName!;
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>()
                .RenameRepoAsync(prodRepo[..prodRepo.IndexOf('/')], prodRepo[(prodRepo.IndexOf('/') + 1)..], "marketing", ct);
            // ...having brought in development's code branch, protected, at a commit development's
            // own repository no longer holds.
            var renamed = $"{prodRepo[..prodRepo.IndexOf('/')]}/marketing";
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            await using var stale = repository.Open(renamed);
            var commit = await stale.CommitAsync(new Dictionary<string, byte[]> { ["stale.txt"] = "stale"u8.ToArray() }, [], "stale", repository.Bot, repository.Bot, ct);
            (await stale.PushAsync("env/development", commit, null, ct)).Should().BeTrue();
            await repository.ProtectAsync(renamed, "env/development", ct);
        }

        // A site left behind by an environment deleted before deletion swept its rows: its own
        // repository, its environment gone. Swept by the unify, not unified.
        var orphanId = Guid.NewGuid();
        var orphanRepo = $"{devRepo[..devRepo.IndexOf('/')]}/site-{orphanId}";
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>()
                .CreateRepoAsync(orphanRepo[..orphanRepo.IndexOf('/')], orphanRepo[(orphanRepo.IndexOf('/') + 1)..], "main", ct);
        }
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var copy = conn.CreateCommand();
            copy.CommandText = """
                CREATE TEMP TABLE orphan AS SELECT * FROM sites.sites WHERE "Id" = @from;
                UPDATE orphan SET "Id" = @id, "EnvironmentId" = @gone, "GitRepoFullName" = @repo, "EnvironmentKey" = 'left-behind';
                INSERT INTO sites.sites SELECT * FROM orphan;
                """;
            copy.Parameters.AddWithValue("from", rows.Single(x => x.EnvironmentId == devId).Id);
            copy.Parameters.AddWithValue("id", orphanId);
            copy.Parameters.AddWithValue("gone", Guid.NewGuid());
            copy.Parameters.AddWithValue("repo", orphanRepo);
            await copy.ExecuteNonQueryAsync(ct);
        }

        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<CodeRepoUnifier>().UnifyAsync(tenantId, ct)).Should().BeTrue();
        }
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var left = conn.CreateCommand();
            left.CommandText = """SELECT count(*) FROM sites.sites WHERE "Id" = @id""";
            left.Parameters.AddWithValue("id", orphanId);
            ((long)(await left.ExecuteScalarAsync(ct))!).Should().Be(0, "a deleted environment's site is swept");
        }
        using (var http = new HttpClient { BaseAddress = new Uri(_forgejo!.BaseUrl) })
        {
            http.DefaultRequestHeaders.Add("Authorization", $"token {_forgejo.Token}");
            (await http.GetAsync($"/api/v1/repos/{orphanRepo}", ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
        }

        rows = await Sites();
        var shared = rows.Select(x => x.GitRepoFullName).Distinct().Should().ContainSingle().Subject!;
        shared.Should().EndWith("/marketing", "the repository takes the site's key as its name");
        rows.Single(x => x.EnvironmentId == devId).GitReleaseBranch.Should().Be("env/development");
        rows.Single(x => x.EnvironmentId == tenantId).GitReleaseBranch.Should().Be("release");
        (await Exported(await Env(devId))).Should().Be(before.Dev, "development's live commit is the same commit, now on its branch");
        (await Exported(await Env(tenantId))).Should().Be(before.Prod);
        using (var scope = host.Services.CreateScope())
        {
            var forgejo = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>();
            var branches = await forgejo.ListBranchesAsync(shared[..shared.IndexOf('/')], shared[(shared.IndexOf('/') + 1)..], ct);
            branches.Select(b => b.Name).Should().Contain(["release", "main", "env/development", "import/development/main"]);
            using var http = new HttpClient { BaseAddress = new Uri(_forgejo!.BaseUrl) };
            http.DefaultRequestHeaders.Add("Authorization", $"token {_forgejo.Token}");
            (await http.GetAsync($"/api/v1/repos/{devRepo}", ct)).StatusCode
                .Should().Be(System.Net.HttpStatusCode.NotFound, "the old repository is deleted: its branches are in the shared one");
            var protectedBranches = (await http.GetFromJsonAsync<JsonElement>($"/api/v1/repos/{shared}/branch_protections", ct))
                .EnumerateArray().Select(p => p.GetProperty("rule_name").GetString()).ToList();
            protectedBranches.Should().Contain(["release", "env/development"],
                "every branch an environment builds from takes pushes from the platform only, once shared");
        }

        // Done once: a run after it only deletes what an earlier run archived, never a repository in use.
        // And a deployment afterwards still finds the site's code.
        var leftover = $"{shared[..shared.IndexOf('/')]}/left-over-{Guid.NewGuid():N}"[..60];
        using (var scope = host.Services.CreateScope())
        {
            var forgejo = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.ForgejoClient>();
            await forgejo.CreateRepoAsync(leftover[..leftover.IndexOf('/')], leftover[(leftover.IndexOf('/') + 1)..], "main", ct);
            await forgejo.ArchiveRepoAsync(leftover[..leftover.IndexOf('/')], leftover[(leftover.IndexOf('/') + 1)..], ct);
            await forgejo.ArchiveRepoAsync(shared[..shared.IndexOf('/')], shared[(shared.IndexOf('/') + 1)..], ct);
            (await scope.ServiceProvider.GetRequiredService<CodeRepoUnifier>().UnifyAsync(tenantId, ct)).Should().BeFalse();
            using var http = new HttpClient { BaseAddress = new Uri(_forgejo!.BaseUrl) };
            http.DefaultRequestHeaders.Add("Authorization", $"token {_forgejo.Token}");
            (await http.GetAsync($"/api/v1/repos/{leftover}", ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
            (await http.GetAsync($"/api/v1/repos/{shared}", ct)).IsSuccessStatusCode.Should().BeTrue("a site still names it");
            using var unarchive = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/repos/{shared}") { Content = JsonContent.Create(new { archived = false }) };
            (await http.SendAsync(unarchive, ct)).EnsureSuccessStatusCode();
        }
        var site = rows.Single(x => x.EnvironmentId == devId).Id;
        (await client.SendAsync(Req(HttpMethod.Put, $"/api/admin/sites/{site}/search", owner, $"{slug}/development",
            new { indexable = false, exclude = Array.Empty<string>(), include = Array.Empty<string>() }), ct)).EnsureSuccessStatusCode();
        var again = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, $"{slug}/development",
            new { name = "Hide it" }), ct), ct)).GetProperty("migrationId").GetGuid();
        var (prodNow, devNow) = (await Env(tenantId), await Env(devId));
        await Engine(m => m.ApplyAsync(prodNow, devNow, again, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct));
        (await Exported(await Env(tenantId))).Should().Contain("\"Indexable\":false");

        // GC3.7: before deploying development, what of its code a deployment would leave behind --
        // someone's IDE edits not committed -- asked from production's console about development.
        using (var scope = host.Services.CreateScope())
        using (RlsScope.Environment(tenantId, devId))
        {
            var git = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.SiteGitService>();
            var head = await git.HeadShaAsync(shared, "main", ct);
            var db = scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>();
            db.Drafts.Add(new Dcms.Shared.Data.Sites.SiteDraft
            {
                Id = Guid.NewGuid(), TenantId = tenantId, EnvironmentId = devId, SiteId = site, UserId = owner, Branch = "main",
                BaseSha = head, DefinitionJson = """{"files":{"index.html":"<p>not committed</p>"}}""",
            });
            await db.SaveChangesAsync(ct);
        }
        var status = await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/environments/code-status?of={devId}", owner, slug), ct), ct);
        var marketing = status.EnumerateArray().Single(x => x.GetProperty("kind").GetString() == "sites");
        marketing.GetProperty("id").GetGuid().Should().Be(site);
        marketing.GetProperty("drafts").EnumerateArray().Select(x => x.GetString()).Should().Equal("main");

        // An environment that goes takes its rows, never the repository every other environment builds from.
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Tenancy.TenantDeleter>().DeleteEnvironmentAsync(tenantId, devId, ct)).Should().NotBeNull();
        }
        (await Sites()).Select(x => x.EnvironmentId).Should().Equal([tenantId]);
        using (var http = new HttpClient { BaseAddress = new Uri(_forgejo!.BaseUrl) })
        {
            http.DefaultRequestHeaders.Add("Authorization", $"token {_forgejo.Token}");
            (await http.GetAsync($"/api/v1/repos/{shared}", ct)).IsSuccessStatusCode.Should().BeTrue("production's site still builds from it");
        }
        // And the site that goes last takes it.
        using (var scope = host.Services.CreateScope())
        {
            var prodSite = (await Sites()).Single().Id;
            using var rls = RlsScope.Environment(tenantId, tenantId);
            (await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.SiteDeleter>().DeleteAsync(prodSite, tenantId, ct))!.RepoDeleted.Should().BeTrue();
        }
    }

    /// <summary>
    /// ADR 0045: a site's code is its environment's. Born in development it builds from
    /// env/development and works on development/…; from there nobody opens, branches, commits to
    /// or merges production's branches. A row made before the rule is moved onto its own branches.
    /// </summary>
    [DockerFact]
    public async Task An_environment_changes_only_its_own_code()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "codelock-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), await Env(tenantId), ct);
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{tenantId}", owner, slug, new { promotesFrom = new[] { devId } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        var dev = $"{slug}/development";
        async Task<Guid> NewSite(string name)
        {
            var id = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", owner, dev,
                new { name, renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
            (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{id}/git/provision", owner, dev), ct)).IsSuccessStatusCode.Should().BeTrue();
            return id;
        }
        async Task<Dcms.Shared.Data.Sites.Site> Row(Guid id)
        {
            using var scope = host.Services.CreateScope();
            using var rls = RlsScope.Platform();
            return await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>().Sites.IgnoreQueryFilters()
                .AsNoTracking().FirstAsync(x => x.Id == id, ct);
        }

        var site = await NewSite("Portal");
        var row = await Row(site);
        (row.GitReleaseBranch, row.GitDefaultBranch).Should().Be(("env/development", "development/main"));

        // Production's main is not development's to open: the IDE opens its own branch instead.
        (await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{site}/ide?branch=main", owner, dev), ct), ct))
            .GetProperty("branch").GetString().Should().Be("development/main");
        var branch = (await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/branches", owner, dev,
            new { name = "login", from = "development/main" }), ct), ct)).GetProperty("name").GetString();
        branch.Should().Be("development/login");
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/branches", owner, dev,
            new { name = "copy", from = "main" }), ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict, "code is not branched from another environment");
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/commit", owner, dev,
            new { branch = "development/main", targetBranch = "main", message = "into production's" }), ct))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/merge", owner, dev,
            new { head = "main", @base = "development/main" }), ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        var listed = (await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/admin/sites/{site}/git/branches", owner, dev), ct), ct))
            .EnumerateArray().Select(b => b.GetProperty("name").GetString()).ToList();
        listed.Should().Contain(["env/development", "development/main", "development/login"]).And.NotContain(["main", "release"]);

        // A row from before the rule: born here, building from release and opening main.
        var legacy = await NewSite("Legacy");
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var old = conn.CreateCommand();
            old.CommandText = """UPDATE sites.sites SET "GitReleaseBranch" = 'release', "GitDefaultBranch" = 'main' WHERE "Id" = @id""";
            old.Parameters.AddWithValue("id", legacy);
            await old.ExecuteNonQueryAsync(ct);
        }
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<CodeBranchHomes>().RehomeAsync(tenantId, ct)).Should().Be(1);
            (await scope.ServiceProvider.GetRequiredService<CodeBranchHomes>().RehomeAsync(tenantId, ct)).Should().Be(0, "a row at home stays");
        }
        row = await Row(legacy);
        (row.GitReleaseBranch, row.GitDefaultBranch).Should().Be(("env/development", "development/main"));

        // Outside the console: once production has the site too, someone who edits only in
        // development pushes to development's branches and to none of production's.
        var cut = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, dev,
            new { name = "Portal" }), ct), ct)).GetProperty("migrationId").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ApplyAsync(await Env(tenantId), await Env(devId), cut, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct);
            (await scope.ServiceProvider.GetRequiredService<CodeRepoUnifier>().UnifyAsync(tenantId, ct)).Should().BeTrue();
        }
        var editor = Guid.NewGuid();
        var editorEmail = $"{editor:N}@dcms.test";
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                WITH role AS (
                    INSERT INTO tenancy.tenant_roles ("Id", "TenantId", "EnvironmentId", "Name", "IsSystem")
                    VALUES (gen_random_uuid(), @tenant, @env, 'Site editor', false) RETURNING "Id"),
                grant_it AS (
                    INSERT INTO tenancy.tenant_role_permissions ("Id", "TenantId", "EnvironmentId", "TenantRoleId", "Permission")
                    SELECT gen_random_uuid(), @tenant, @env, "Id", 'site:edit' FROM role),
                membership AS (
                    INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
                    VALUES (gen_random_uuid(), @tenant, @user, @email, now()) RETURNING "Id")
                INSERT INTO tenancy.member_roles ("Id", "TenantId", "EnvironmentId", "MembershipId", "TenantRoleId")
                SELECT gen_random_uuid(), @tenant, @env, membership."Id", role."Id" FROM membership, role;
                """;
            insert.Parameters.AddWithValue("tenant", tenantId);
            insert.Parameters.AddWithValue("env", devId);
            insert.Parameters.AddWithValue("user", editor);
            insert.Parameters.AddWithValue("email", editorEmail);
            await insert.ExecuteNonQueryAsync(ct);
        }
        var login = $"dev{slug[^8..]}";
        await _forgejo!.CreateUserAsync(login, editorEmail);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.RepoAccessReconciler>().ReconcileUserAsync(tenantId, editor, editorEmail, ct);
        }
        var repo = (await Row(site)).GitRepoFullName!;
        async Task<List<string?>> Pushers(string rule) =>
            [.. (await _forgejo.GetJsonAsync($"/api/v1/repos/{repo}/branch_protections/{Uri.EscapeDataString(rule)}"))
                .GetProperty("push_whitelist_usernames").EnumerateArray().Select(u => u.GetString())];
        (await Pushers("development/**")).Should().Contain(login);
        (await Pushers("*")).Should().NotContain(login, "production's main is not theirs");
        (await Pushers("release")).Should().Equal("bot");

        // Deploying moves the pointer: a new environment's live branch starts at the deployed commit
        // itself, and a later deployment fast-forwards it -- one commit id in both environments.
        async Task<string?> Head(string branch)
        {
            using var scope = host.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.SiteGitService>().HeadShaAsync(repo, branch, ct);
        }
        var stagingId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug,
            new { name = "staging", from = devId, empty = true }), ct), ct)).GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(stagingId), await Env(devId), ct);
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await Head("env/staging")).Should().Be(await Head("env/development"));

        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            await using var clone = repository.Open(repo);
            var tip = (await clone.ResolveAsync("env/development", ct))!;
            var files = await clone.ReadTreeAsync(tip, ct);
            files["about.html"] = "<p>about</p>"u8.ToArray();
            var next = await clone.CommitAsync(files, [tip], "About page", repository.Bot, repository.Bot, ct);
            (await clone.PushAsync("env/development", next, tip, ct)).Should().BeTrue();
        }
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{stagingId}", owner, slug, new { promotesFrom = new[] { devId } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        var about = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, dev,
            new { name = "About" }), ct), ct)).GetProperty("migrationId").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ApplyAsync(await Env(stagingId), await Env(devId), about, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct);
        }
        (await Head("env/staging")).Should().Be(await Head("env/development"), "a fast-forward, not a copy of the files");
    }

    /// <summary>
    /// GC4.2: the configuration repository is read by whoever deploys or manages environments and
    /// pushed to by holders of environments:commit -- never onto an environment's own branch.
    /// </summary>
    [DockerFact]
    public async Task A_site_whose_code_here_is_a_copy_of_the_same_files_is_never_a_conflict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "codecopy-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), await Env(tenantId), ct);
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{tenantId}", owner, slug, new { promotesFrom = new[] { devId } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct)).Should().BeTrue();
        }
        var dev = $"{slug}/development";
        var site = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", owner, dev,
            new { name = "Portal", renderMode = "StaticPrerender" }), ct), ct)).GetProperty("id").GetGuid();
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/sites/{site}/git/provision", owner, dev), ct)).IsSuccessStatusCode.Should().BeTrue();
        var cut = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, dev,
            new { name = "Portal" }), ct), ct)).GetProperty("migrationId").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>()
                .ApplyAsync(await Env(tenantId), await Env(devId), cut, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct);
        }

        // Production's code becomes a copy of the same files under another commit id, as a deployment
        // onto a branch that had moved on leaves it.
        Dcms.Shared.Data.Sites.Site prodSite;
        using (var scope = host.Services.CreateScope())
        using (RlsScope.Platform())
        {
            prodSite = await scope.ServiceProvider.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>().Sites.IgnoreQueryFilters().AsNoTracking()
                .FirstAsync(x => x.TenantId == tenantId && x.EnvironmentId == tenantId && x.Name == "Portal", ct);
        }
        using (var scope = host.Services.CreateScope())
        {
            await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(prodSite.GitRepoFullName!);
            var head = (await git.ResolveAsync(prodSite.GitReleaseBranch, ct))!;
            var copy = await git.CommitAsync(await git.ReadTreeAsync(head, ct), [head], "A copy", ("ci", "ci@dcms.test"), ("ci", "ci@dcms.test"), ct);
            (await git.TreeAsync(copy, ct)).Should().Be(await git.TreeAsync(head, ct));
            (await git.PushAsync(prodSite.GitReleaseBranch, copy, head, ct)).Should().BeTrue();
        }

        // The site moves into a solution in development, which production then installs: its add
        // meets production's copy -- the same site, found already here.
        using (var scope = host.Services.CreateScope())
        {
            var migrator = scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>();
            var web = await migrator.CreateSolutionAsync(await Env(devId), "web", "Web", null, ct);
            var key = prodSite.EnvironmentKey!;
            await migrator.MoveAsync(await Env(devId), "sites", key, web.Id, null, ct);
            var webProd = await migrator.InstallAsync(web, await Env(tenantId), ct);
            var webDev = await migrator.SolutionViewAsync(await Env(devId), web.Id, ct);
            var pending = await migrator.PendingAsync(webProd, webDev, ct);
            pending.SelectMany(p => p.Changes).Where(c => c.Change.Kind == "sites")
                .Should().OnlyContain(c => c.Outcome == ChangeOutcome.Already, "the same files under another commit id are the same site");
            await migrator.ApplyAsync(webProd, webDev, pending[^1].Migration.MigrationId, new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct);
            (await migrator.UnpublishedAsync(await migrator.SolutionViewAsync(await Env(tenantId), web.Id, ct), ct)).Should().BeEmpty("production keeps its own commit, as deployed");
        }
    }

    [DockerFact]
    public async Task The_configuration_repository_is_open_to_who_works_with_environments_and_its_branches_stay_the_platforms()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "cfgaccess-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var ownerEmail = $"{owner:N}@dcms.test";
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail }), ct), ct)).GetProperty("tenantId").GetGuid();
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(
                await EnvironmentTarget.LoadAsync(host.Services, tenantId, devId), await EnvironmentTarget.LoadAsync(host.Services, tenantId, tenantId), ct);
        }
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }

        // A deployer: environments:promote alone, in production.
        var deployer = Guid.NewGuid();
        var deployerEmail = $"deployer-{deployer:N}@dcms.test";
        var editor = Guid.NewGuid();
        var editorEmail = $"editor-{editor:N}@dcms.test";
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            foreach (var (user, email, permission) in new[] { (deployer, deployerEmail, "environments:promote"), (editor, editorEmail, "content:read") })
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText = """
                    WITH role AS (
                        INSERT INTO tenancy.tenant_roles ("Id", "TenantId", "EnvironmentId", "Name", "IsSystem")
                        VALUES (gen_random_uuid(), @tenant, @tenant, @name, false) RETURNING "Id"),
                    grant_it AS (
                        INSERT INTO tenancy.tenant_role_permissions ("Id", "TenantId", "EnvironmentId", "TenantRoleId", "Permission")
                        SELECT gen_random_uuid(), @tenant, @tenant, "Id", @permission FROM role),
                    membership AS (
                        INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
                        VALUES (gen_random_uuid(), @tenant, @user, @email, now()) RETURNING "Id")
                    INSERT INTO tenancy.member_roles ("Id", "TenantId", "EnvironmentId", "MembershipId", "TenantRoleId")
                    SELECT gen_random_uuid(), @tenant, @tenant, membership."Id", role."Id" FROM membership, role;
                    """;
                insert.Parameters.AddWithValue("tenant", tenantId);
                insert.Parameters.AddWithValue("user", user);
                insert.Parameters.AddWithValue("email", email);
                insert.Parameters.AddWithValue("name", "Role " + permission);
                insert.Parameters.AddWithValue("permission", permission);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
        var suffix = slug[^8..];
        foreach (var (login, email) in new[] { ($"own{suffix}", ownerEmail), ($"dep{suffix}", deployerEmail), ($"edi{suffix}", editorEmail) })
        {
            await _forgejo!.CreateUserAsync(login, email);
        }
        using (var scope = host.Services.CreateScope())
        {
            var reconciler = scope.ServiceProvider.GetRequiredService<Dcms.AdminApi.Sites.Git.RepoAccessReconciler>();
            await reconciler.ReconcileUserAsync(tenantId, owner, ownerEmail, ct);
            await reconciler.ReconcileUserAsync(tenantId, deployer, deployerEmail, ct);
            await reconciler.ReconcileUserAsync(tenantId, editor, editorEmail, ct);
        }

        var repo = $"tenant-{slug}/{LaneRepos.Default}";
        async Task<string?> Access(string login)
        {
            var collaborators = await _forgejo!.GetJsonAsync($"/api/v1/repos/{repo}/collaborators");
            return collaborators.EnumerateArray().Any(c => c.GetProperty("login").GetString() == login)
                ? (await _forgejo.GetJsonAsync($"/api/v1/repos/{repo}/collaborators/{login}/permission")).GetProperty("permission").GetString()
                : null;
        }
        (await Access($"own{suffix}")).Should().Be("write", "the owner holds environments:commit");
        (await Access($"dep{suffix}")).Should().Be("read", "deploying reads, never pushes");
        (await Access($"edi{suffix}")).Should().BeNull("content alone sees no configuration");
        // The workspace's organization is listed to whoever may reach one of its repositories, and only them.
        var team = (await _forgejo!.GetJsonAsync($"/api/v1/orgs/tenant-{slug}/teams")).EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == Dcms.AdminApi.Sites.Git.RepoAccessReconciler.MembersTeam).GetProperty("id").GetInt64();
        (await _forgejo.GetJsonAsync($"/api/v1/teams/{team}/members")).EnumerateArray().Select(m => m.GetProperty("login").GetString())
            .Should().BeEquivalentTo([$"own{suffix}", $"dep{suffix}"]);
        (await _forgejo.GetJsonAsync($"/api/v1/teams/{team}/repos")).EnumerateArray().Should().BeEmpty("the team only lists the workspace");
        var protections = (await _forgejo!.GetJsonAsync($"/api/v1/repos/{repo}/branch_protections"))
            .EnumerateArray().Select(p => p.GetProperty("rule_name").GetString()).ToList();
        protections.Should().Contain(["production", "development"], "an environment's branch takes pushes from the platform only");

        // GC4.1: a branch pushed from outside is checked, and the outcome posted on each commit.
        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            var validator = scope.ServiceProvider.GetRequiredService<ConfigPushValidator>();
            await using var git = repository.Open(repo);
            var head = await git.ResolveAsync("development", ct);
            var tree = await git.ReadTreeAsync(head!, ct);
            var me = ("Someone", ownerEmail);
            var clean = await git.CommitAsync(tree, [head!], "Nothing new", me, me, ct);
            var leaked = new SortedDictionary<string, byte[]>(tree, StringComparer.Ordinal)
            {
                ["notes/key.json"] = System.Text.Encoding.UTF8.GetBytes("""{"token":"glpat-abcdefghijklmnopqrstu"}"""),
            };
            var bad = await git.CommitAsync(leaked, [clean], "Oops", me, me, ct);
            (await git.PushAsync("feature/x", bad, null, ct)).Should().BeTrue("anyone with write pushes a branch of their own");

            (await validator.ValidateAsync(repo, clean, ct)).Should().BeEmpty();
            (await validator.ValidateAsync(repo, bad, ct)).Should().ContainSingle().Which.Should().StartWith("notes/key.json");
            (await repository.CheckAsync(repo, clean, ct)).Should().Be("success");
            (await repository.CheckAsync(repo, bad, ct)).Should().Be("failure");
            (await repository.CheckAsync(repo, head!, ct)).Should().BeNull("never checked");

            // The push's webhook queues that check for the configuration repository.
            var payload = System.Text.Json.JsonSerializer.Serialize(new { @ref = "refs/heads/feature/x", after = bad, repository = new { full_name = repo } });
            var hook = new HttpRequestMessage(HttpMethod.Post, "/api/internal/git/webhook") { Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json") };
            hook.Headers.Add("X-Gitea-Signature", Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(WebhookSecret), System.Text.Encoding.UTF8.GetBytes(payload))).ToLowerInvariant());
            var queued = await Json(await client.SendAsync(hook, ct), ct);
            queued.GetProperty("configuration").GetString().Should().Be(bad);
        }
    }

    /// <summary>
    /// GC4.3: a branch pushed from outside deploys into an environment that takes from it -- only
    /// once every commit it brings passed its check -- as a merge on the environment's branch.
    /// </summary>
    [DockerFact]
    public async Task A_checked_outside_branch_deploys_into_an_environment_that_takes_from_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "branchdeploy-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), await Env(tenantId), ct);
        }
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }
        await Env(devId); // the admin API's environments, as converted

        // Someone's branch: development's configuration plus a role, committed and pushed by hand.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, $"{slug}/development", new { name = "Reviewers", permissions = new[] { "content:read" } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        var cut = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, $"{slug}/development", new { name = "Reviewers" }), ct), ct);
        var repo = $"tenant-{slug}/{LaneRepos.Default}";
        string mine = "", bad;
        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            await using var git = repository.Open(repo);
            var prodHead = (await Env(tenantId)).HeadCommit!;
            var me = ("Someone", "someone@dcms.test");
            var tree = await git.ReadTreeAsync(cut.GetProperty("commit").GetString()!, ct);
            var leaked = new SortedDictionary<string, byte[]>(tree, StringComparer.Ordinal)
            {
                ["notes/key.json"] = System.Text.Encoding.UTF8.GetBytes("""{"token":"glpat-abcdefghijklmnopqrstu"}"""),
            };
            bad = await git.CommitAsync(leaked, [prodHead], "Reviewers, with a key", me, me, ct);
            (await git.PushAsync("feature/reviewers", bad, null, ct)).Should().BeTrue();
            // A status anyone who may push can set says nothing to the gate.
            await repository.SetCheckAsync(repo, bad, "success", "forged", ct);
        }

        // Production does not take from branches until told to.
        var refused = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/pending?branch=feature/reviewers", owner, slug), ct);
        refused.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString().Should().Be("environments.errors.branchNotSource");
        (await client.SendAsync(Req(HttpMethod.Patch, $"/api/admin/environments/{tenantId}", owner, slug, new { branchSources = "feature/*", requiredApprovals = 1 }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        (await (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/pending?branch=feature/reviewers~1", owner, slug), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString().Should().Be("environments.errors.branchNotSource", "revision syntax is no branch");

        // A commit holding a secret is refused, whatever its status says; the clean one is pending.
        var notChecked = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/pending?branch=feature/reviewers", owner, slug), ct);
        (await notChecked.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString().Should().Be("environments.errors.notChecked");
        using (var scope = host.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<ConfigRepository>();
            await using var git = repository.Open(repo);
            var me = ("Someone", "someone@dcms.test");
            mine = await git.CommitAsync(await git.ReadTreeAsync(cut.GetProperty("commit").GetString()!, ct), [(await Env(tenantId)).HeadCommit!],
                "Reviewers, by hand", me, me, ct);
            (await git.PushAsync("feature/reviewers", mine, bad, ct)).Should().BeTrue();
            (await scope.ServiceProvider.GetRequiredService<ConfigPushValidator>().ValidateAsync(repo, mine, ct)).Should().BeEmpty();
        }
        var pending = (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/pending?branch=feature/reviewers", owner, slug), ct), ct))
            .EnumerateArray().ToList();
        pending.Should().ContainSingle();
        var upTo = pending[0].GetProperty("migration").GetProperty("migrationId").GetGuid();
        var branches = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/branches", owner, slug), ct), ct);
        var feature = branches.EnumerateArray().Single(b => b.GetProperty("name").GetString() == "feature/reviewers");
        feature.GetProperty("check").GetString().Should().Be("success");
        feature.GetProperty("deploysHere").GetBoolean().Should().BeTrue();

        // One approval needed: not yet.
        async Task Deploy()
        {
            using var scope = host.Services.CreateScope();
            var migrator = scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>();
            var prod = await Env(tenantId);
            await migrator.ApplyAsync(prod, await migrator.BranchSourceAsync(prod, "feature/reviewers", ct), upTo,
                new Dictionary<string, string>(), new EnvironmentApplier(owner, false), ct);
        }
        (await FluentActions.Awaiting(Deploy).Should().ThrowAsync<EnvironmentMigrationException>()).Which.Key.Should().Be("environments.errors.needsApproval");

        // A deploy request, approved in Forgejo by a member who may deploy into production.
        var request = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/deploy-requests", owner, slug, new { branch = "feature/reviewers" }), ct), ct);
        var number = request.GetProperty("number").GetInt64();
        var reviewer = Guid.NewGuid();
        var reviewerEmail = $"reviewer-{reviewer:N}@dcms.test";
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                WITH role AS (
                    INSERT INTO tenancy.tenant_roles ("Id", "TenantId", "EnvironmentId", "Name", "IsSystem")
                    VALUES (gen_random_uuid(), @tenant, @tenant, 'Deployers', false) RETURNING "Id"),
                grant_it AS (
                    INSERT INTO tenancy.tenant_role_permissions ("Id", "TenantId", "EnvironmentId", "TenantRoleId", "Permission")
                    SELECT gen_random_uuid(), @tenant, @tenant, "Id", 'environments:promote' FROM role),
                membership AS (
                    INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
                    VALUES (gen_random_uuid(), @tenant, @user, @email, now()) RETURNING "Id")
                INSERT INTO tenancy.member_roles ("Id", "TenantId", "EnvironmentId", "MembershipId", "TenantRoleId")
                SELECT gen_random_uuid(), @tenant, @tenant, membership."Id", role."Id" FROM membership, role;
                """;
            insert.Parameters.AddWithValue("tenant", tenantId);
            insert.Parameters.AddWithValue("user", reviewer);
            insert.Parameters.AddWithValue("email", reviewerEmail);
            await insert.ExecuteNonQueryAsync(ct);
        }
        // The requester cannot approve their own deployment; the member who may deploy here does.
        var mine2 = await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/deploy-requests/{number}/approve", owner, slug), ct), ct);
        mine2.GetProperty("approvals").GetInt32().Should().Be(1, "recorded");
        (await FluentActions.Awaiting(Deploy).Should().ThrowAsync<EnvironmentMigrationException>())
            .Which.Key.Should().Be("environments.errors.needsApproval", "the deployer's own approval does not count");
        await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/environments/deploy-requests/{number}/approve", reviewer, slug), ct), ct);
        var requests = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/deploy-requests", owner, slug), ct), ct);
        requests.EnumerateArray().Single().GetProperty("approvals").GetInt32().Should().Be(2);

        await Deploy();
        var roles = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", owner, slug), ct), ct);
        roles.EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().Contain("Reviewers");
        using (var scope = host.Services.CreateScope())
        {
            await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(repo);
            var head = (await Env(tenantId)).HeadCommit!;
            (await git.IsAncestorAsync(mine, head, ct)).Should().BeTrue("production's branch merged the branch's commit");
        }
        (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/pending?branch=feature/reviewers", owner, slug), ct), ct))
            .EnumerateArray().Should().BeEmpty("taken, it is no longer pending");
        (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/deploy-requests", owner, slug), ct), ct))
            .EnumerateArray().Should().BeEmpty("deployed, the request is answered, and its approvals go with it");
    }

    private sealed class JobRun(Guid tenantId, CancellationToken ct) : Dcms.Shared.Jobs.IJobContext
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public Guid? TenantId => tenantId;
        public Guid? EnvironmentId => tenantId;
        public Guid? ParentId => null;
        public int Attempt => 1;
        public CancellationToken Cancellation => ct;
        public ValueTask ReportAsync(long done, long? total = null, string? stageKey = null) => ValueTask.CompletedTask;
    }

    [DockerFact]
    public async Task A_preview_branch_gets_an_environment_that_follows_it_and_goes_with_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "preview-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), await Env(tenantId), ct);
        }
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }
        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/preview-branches", owner, slug, new { patterns = "feature/*" }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        var repo = $"tenant-{slug}/{LaneRepos.Default}";
        var before = (await Env(devId)).HeadCommit!;

        async Task<JsonElement> Pushed(string sha)
        {
            using var scope = host.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var job = ActivatorUtilities.CreateInstance<ConfigValidatePushJob>(sp, ActivatorUtilities.CreateInstance<PreviewEnvironments>(sp));
            return JsonSerializer.SerializeToElement(await job.RunAsync(new ConfigValidatePushPayload(repo, sha, "feature/x"), new JobRun(tenantId, ct)));
        }
        async Task Push(string sha, string? expected)
        {
            using var scope = host.Services.CreateScope();
            await using var git = scope.ServiceProvider.GetRequiredService<ConfigRepository>().Open(repo);
            (await git.PushAsync("feature/x", sha, expected, ct)).Should().BeTrue();
        }

        // The first push makes the preview, forked from development's committed state.
        await Push(before, null);
        await Pushed(before);
        var name = PreviewEnvironments.NameOf("feature/x");
        var preview = (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", owner, slug), ct), ct))
            .GetProperty("environments").EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);
        var previewId = preview.GetProperty("id").GetGuid();
        (await Env(previewId)).BranchName.Should().Be("preview/feature/x");

        // Development commits a role; the branch moves to that commit; the preview has it.
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/roles", owner, $"{slug}/development", new { name = "Previewers", permissions = new[] { "content:read" } }), ct))
            .IsSuccessStatusCode.Should().BeTrue();
        var cut = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments/migrations", owner, $"{slug}/development", new { name = "Previewers" }), ct), ct))
            .GetProperty("commit").GetString()!;
        await Push(cut, before);
        (await Pushed(cut)).GetProperty("deployed").EnumerateArray().Select(d => d.GetString()).Should().Contain(d => d!.StartsWith(name + ": previewed"));
        var roles = await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", owner, $"{slug}/{name}"), ct), ct);
        roles.EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().Contain("Previewers");

        // The branch is deleted: so is its preview.
        (await Pushed(new string('0', 40))).GetProperty("previewRemoved").GetBoolean().Should().BeTrue();
        (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments", owner, slug), ct), ct))
            .GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString()).Should().NotContain(name);
    }

    [DockerFact]
    public async Task The_configuration_repository_mirrors_to_a_remote_whose_token_is_never_shown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "mirror-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }

        foreach (var refused in new[] { "http://203.0.113.5/a/b.git", "https://10.0.0.5/a/b.git", "https://localhost/a.git", "https://user:pw@203.0.113.5/a.git", "https://forgejo/a.git" })
        {
            (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/config/mirrors", owner, slug, new { address = refused, token = "t" }), ct))
                .StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest, refused);
        }
        (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/config/mirrors?repo=someone-else/configuration", owner, slug), ct))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound, "only the workspace's own repositories");

        var added = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/config/mirrors", owner, slug,
            new { address = "https://203.0.113.5/acme/config.git", username = "bot", token = "very-secret-token" }), ct), ct);
        var name = added.GetProperty("name").GetString()!;
        var list = await client.SendAsync(Req(HttpMethod.Get, "/api/admin/config/mirrors", owner, slug), ct);
        var text = await list.Content.ReadAsStringAsync(ct);
        text.Should().Contain("203.0.113.5/acme/config.git").And.NotContain("very-secret-token");
        (await client.SendAsync(Req(HttpMethod.Delete, $"/api/admin/config/mirrors/{name}", owner, slug), ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/config/mirrors", owner, slug), ct), ct)).GetArrayLength().Should().Be(0);
    }

    [DockerFact]
    public async Task Content_goes_into_git_only_where_opted_in_and_opting_out_removes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "content-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development" }), ct), ct))
            .GetProperty("id").GetGuid();
        async Task<TenantEnvironment> Env(Guid id) => await EnvironmentTarget.LoadAsync(host.Services, tenantId, id);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(await Env(devId), await Env(tenantId), ct);
        }
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().ConvertAsync(tenantId, scope.ServiceProvider.GetRequiredService<ConfigRepository>(), ct);
        }
        await Env(devId); // the admin API's environments, as converted
        var dev = $"{slug}/development";
        var news = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/plugins/instances", owner, dev,
            new { pluginId = "blog", slug = "news", name = "News", config = "{}" }), ct), ct)).GetProperty("id").GetGuid();
        var post = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/content", owner, dev,
            new { pluginInstanceId = news, contentType = "post", slug = "hello", data = new { title = "Hello", body = "<p>x</p>" } }), ct), ct)).GetProperty("id").GetGuid();
        await Json(await client.SendAsync(Req(HttpMethod.Post, $"/api/admin/content/{post}/publish", owner, dev), ct), ct);

        async Task<List<string>> Uncommitted() => [.. (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", owner, dev), ct), ct))
            .EnumerateArray().Select(c => $"{c.GetProperty("kind").GetString()}/{c.GetProperty("key").GetString()}")];

        (await Uncommitted()).Should().Contain("plugins/news").And.NotContain(c => c.StartsWith("content/"), "content stays out of git by default");

        var opted = await Json(await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/content", owner, dev, new { patterns = "news/*" }), ct), ct);
        opted.GetProperty("types").EnumerateArray().Single().GetProperty("count").GetInt32().Should().Be(1);
        (await Uncommitted()).Should().Contain("content/news/post/hello");

        (await client.SendAsync(Req(HttpMethod.Put, "/api/admin/environments/git/content", owner, dev, new { patterns = "" }), ct)).IsSuccessStatusCode.Should().BeTrue();
        (await Uncommitted()).Should().NotContain(c => c.StartsWith("content/"), "out of git again, and nothing removed");
    }

    [DockerFact]
    public async Task Sites_from_before_readable_keys_get_one_in_every_environment_without_a_change()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Host();
        var client = Dcms.IntegrationTests.Jobs.QueuedJobs.Client(host);
        var slug = "sitekeys-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var tenantId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct), ct)).GetProperty("tenantId").GetGuid();
        await EnvironmentTarget.OpenAsync(host.Services, slug);
        var created = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/sites", owner, slug, new { name = "Hr Portal!", renderMode = "ReactApp" }), ct), ct);
        var siteId = created.GetProperty("id").GetGuid();
        await using var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        async Task<List<string?>> Keys()
        {
            await using var q = conn.CreateCommand();
            q.CommandText = """SELECT "EnvironmentKey" FROM sites.sites WHERE "TenantId" = @t ORDER BY "EnvironmentId" """;
            q.Parameters.AddWithValue("t", tenantId);
            var keys = new List<string?>();
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) keys.Add(r.IsDBNull(0) ? null : r.GetString(0));
            return keys;
        }
        (await Keys()).Single().Should().Be("hr-portal", "a new site gets a readable key");

        // As a site from before keys: none, so its id is its key; copied into development under it.
        await using (var old = conn.CreateCommand())
        {
            old.CommandText = """UPDATE sites.sites SET "EnvironmentKey" = NULL WHERE "Id" = @id""";
            old.Parameters.AddWithValue("id", siteId);
            await old.ExecuteNonQueryAsync(ct);
        }
        var devId = (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/admin/environments", owner, slug, new { name = "development", empty = true }), ct), ct))
            .GetProperty("id").GetGuid();
        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<EnvironmentMigrator>().CopyAsync(
                await EnvironmentTarget.LoadAsync(host.Services, tenantId, devId), await EnvironmentTarget.LoadAsync(host.Services, tenantId, tenantId), ct);
        }
        (await Keys()).Should().BeEquivalentTo([null, siteId.ToString()]);
        async Task<List<string>> SiteChanges(string env) => [.. (await Json(await client.SendAsync(Req(HttpMethod.Get, "/api/admin/environments/changes", owner, env), ct), ct))
            .EnumerateArray().Select(c => $"{c.GetProperty("kind").GetString()}/{c.GetProperty("key").GetString()}").Where(c => c.StartsWith("sites/"))];
        (await SiteChanges(slug)).Should().BeEmpty();
        (await SiteChanges($"{slug}/development")).Should().BeEmpty();

        using (var scope = host.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            await SiteKeyBackfill.ApplyAsync(sp.GetRequiredService<TenancyDbContext>(), sp.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>(),
                sp.GetRequiredService<Dcms.Shared.Data.Cms.CmsDbContext>(), sp.GetRequiredService<Dcms.Shared.Audit.IAuditRecorder>(), NullLogger.Instance, ct);
            await SiteKeyBackfill.ApplyAsync(sp.GetRequiredService<TenancyDbContext>(), sp.GetRequiredService<Dcms.Shared.Data.Sites.SitesDbContext>(),
                sp.GetRequiredService<Dcms.Shared.Data.Cms.CmsDbContext>(), sp.GetRequiredService<Dcms.Shared.Audit.IAuditRecorder>(), NullLogger.Instance, ct);
        }
        (await Keys()).Should().BeEquivalentTo(["hr-portal", "hr-portal"], "the same readable key in every environment, once");
        (await SiteChanges(slug)).Should().BeEmpty("the baselines moved with it");
        (await SiteChanges($"{slug}/development")).Should().BeEmpty();
    }
}
