extern alias AdminApiApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AdminApiApp::Dcms.AdminApi.Tenancy;
using Dcms.IntegrationTests.Tenancy;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dcms.IntegrationTests.Environments;

/// <summary>
/// Lanes (ADR 0046): the main lane ends in production, each service has stages of its own, features
/// follow what they branched from, deployments stay within a lane, and a link across lanes pairs
/// stage with stage.
/// </summary>
[Collection(AdminApiCollection.Name)]
public class EnvironmentLaneTests(AdminApiFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string? target = null, object? body = null, string roles = "")
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles.Length > 0) req.Headers.Add("X-Test-Roles", roles);
        if (target is not null) EnvironmentTarget.Apply(req, target);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private sealed record Workspace(HttpClient Client, string Slug, Guid TenantId, Guid Owner)
    {
        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body, CancellationToken ct, string? target = null) =>
            await Client.SendAsync(Req(method, url, Owner, target ?? Slug, body), ct);

        public async Task<JsonElement> OkAsync(HttpMethod method, string url, object? body, CancellationToken ct, string? target = null)
        {
            var res = await SendAsync(method, url, body, ct, target);
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync(ct));
            return res.StatusCode == HttpStatusCode.NoContent ? default : await res.Content.ReadFromJsonAsync<JsonElement>(ct);
        }

        public async Task<Guid> StageAsync(string name, CancellationToken ct, Guid? lane = null, int? position = null) =>
            (await OkAsync(HttpMethod.Post, "/api/admin/environments", new { name, empty = true, lane, position }, ct)).GetProperty("id").GetGuid();

        public async Task<(List<JsonElement> Environments, List<JsonElement> Lanes)> ListAsync(CancellationToken ct)
        {
            var list = await OkAsync(HttpMethod.Get, "/api/admin/environments", null, ct);
            return ([.. list.GetProperty("environments").EnumerateArray()], [.. list.GetProperty("lanes").EnumerateArray()]);
        }
    }

    private async Task<Workspace> WorkspaceAsync(CancellationToken ct)
    {
        var client = fixture.Factory.CreateClient();
        var slug = "lane-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var res = await client.SendAsync(Req(HttpMethod.Post, "/api/admin/tenants", SuperAdmin, roles: "SuperAdmin",
            body: new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return new(client, slug, (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid(), owner);
    }

    private static Guid[] Sources(List<JsonElement> all, Guid id) =>
        [.. all.Single(e => e.GetProperty("id").GetGuid() == id).GetProperty("promotesFrom").EnumerateArray().Select(x => x.GetGuid())];

    [DockerFact]
    public async Task Stages_go_into_a_lane_at_a_position_and_production_stays_last()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = await WorkspaceAsync(ct);
        var (_, lanes) = await ws.ListAsync(ct);
        lanes.Should().ContainSingle().Which.GetProperty("isMain").GetBoolean().Should().BeTrue("a new workspace has its main lane");

        var development = await ws.StageAsync("development", ct);
        // Between development and production.
        var staging = await ws.StageAsync("staging", ct, position: 1);
        var (all, _) = await ws.ListAsync(ct);
        Sources(all, ws.TenantId).Should().Equal(staging);
        Sources(all, staging).Should().Equal(development);
        Sources(all, development).Should().BeEmpty();
        all.Select(e => e.GetProperty("name").GetString()).Should().Equal("development", "staging", "production");

        (await ws.SendAsync(HttpMethod.Post, "/api/admin/environments", new { name = "after", empty = true, position = 3 }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "nothing comes after production");
        (await ws.SendAsync(HttpMethod.Patch, $"/api/admin/environments/{staging}", new { order = 0 }, ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a stage is not moved past production");

        // A service lane: its own stages, with a new live stage after its first.
        var hr = (await ws.OkAsync(HttpMethod.Post, "/api/admin/environments/lanes", new { name = "HR service" }, ct)).GetProperty("id").GetGuid();
        var hrDev = await ws.StageAsync("hr-dev", ct, hr);
        var hrLive = await ws.StageAsync("hr-live", ct, hr, position: 1);
        (all, lanes) = await ws.ListAsync(ct);
        lanes.Single(l => l.GetProperty("id").GetGuid() == hr).GetProperty("color").GetString().Should().NotBe("harbor", "a new lane takes a free colour");
        Sources(all, hrLive).Should().Equal(hrDev);
        all.Single(e => e.GetProperty("id").GetGuid() == hrDev).GetProperty("laneId").GetGuid().Should().Be(hr);

        // Deployments stay within a lane.
        var refused = await ws.SendAsync(HttpMethod.Patch, $"/api/admin/environments/{hrLive}", new { promotesFrom = new[] { hrDev, staging } }, ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("own lane");

        // A feature is in the lane of what it branches from.
        var feature = (await ws.OkAsync(HttpMethod.Post, "/api/admin/environments", new { name = "hr-feature", from = hrDev, feature = true }, ct))
            .GetProperty("laneId").GetGuid();
        feature.Should().Be(hr);

        // A lane with environments, or the main one, stays.
        (await ws.SendAsync(HttpMethod.Delete, $"/api/admin/environments/lanes/{hr}", null, ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ws.SendAsync(HttpMethod.Delete, $"/api/admin/environments/lanes/{ws.TenantId}", null, ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var empty = (await ws.OkAsync(HttpMethod.Post, "/api/admin/environments/lanes", new { name = "Spare", color = "fern" }, ct)).GetProperty("id").GetGuid();
        (await ws.SendAsync(HttpMethod.Patch, $"/api/admin/environments/lanes/{empty}", new { color = "red;" }, ct)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ws.OkAsync(HttpMethod.Delete, $"/api/admin/environments/lanes/{empty}", null, ct);
    }

    [DockerFact]
    public async Task A_service_environment_becomes_a_lane_of_its_own_and_its_features_follow()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = await WorkspaceAsync(ct);
        // As written before lanes: a service, a feature of it, nothing in a lane.
        var (billing, feature) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var conn = new Npgsql.NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $$"""
                INSERT INTO tenancy.environments ("Id","TenantId","Name","Order","Purpose","PromotesFrom","ForkedFrom","MergesOwnChangesOnly","DeleteWhenMerged","CreatedAt","ReadyAt","RequiredApprovals")
                VALUES ('{{billing}}','{{ws.TenantId}}','billing',1,'Service','{}',NULL,false,false,now(),now(),0),
                       ('{{feature}}','{{ws.TenantId}}','billing-fix',1,'Feature','{{"{"}}{{billing}}{{"}"}}','{{billing}}',true,false,now(),now(),0);
                """;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            await EnvironmentLaneConversion.ApplyAsync(db, NullLogger.Instance, ct);
            await EnvironmentLaneConversion.ApplyAsync(db, NullLogger.Instance, ct); // and again: a no-op
        }
        var (all, lanes) = await ws.ListAsync(ct);
        lanes.Select(l => l.GetProperty("name").GetString()).Should().Equal("Main", "billing");
        var service = all.Single(e => e.GetProperty("id").GetGuid() == billing);
        service.GetProperty("purpose").GetString().Should().Be("stage");
        service.GetProperty("laneId").GetGuid().Should().Be(billing);
        all.Single(e => e.GetProperty("id").GetGuid() == feature).GetProperty("laneId").GetGuid().Should().Be(billing);
        all.Single(e => e.GetProperty("name").GetString() == "production").GetProperty("laneId").GetGuid().Should().Be(ws.TenantId);
    }

    [DockerFact]
    public async Task A_link_across_lanes_points_each_stage_at_its_paired_stage()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = await WorkspaceAsync(ct);
        var development = await ws.StageAsync("development", ct);
        var hr = (await ws.OkAsync(HttpMethod.Post, "/api/admin/environments/lanes", new { name = "HR" }, ct)).GetProperty("id").GetGuid();
        var hrDev = await ws.StageAsync("hr-dev", ct, hr);
        var hrLive = await ws.StageAsync("hr-live", ct, hr, position: 1);
        foreach (var at in new[] { "hr-dev", "hr-live" })
        {
            await ws.OkAsync(HttpMethod.Post, "/api/admin/plugins/instances", new { pluginId = "blog", slug = "news", name = "News", config = "{}" }, ct,
                $"{ws.Slug}/{at}");
        }
        await ws.OkAsync(HttpMethod.Post, $"/api/admin/environments/{development}/links",
            new { kind = "app", targetEnvironmentId = hrDev, targetKey = "news", access = "Read" }, ct);

        using var scope = fixture.Factory.Services.CreateScope();
        var links = scope.ServiceProvider.GetServices<IEnvironmentConfigKind>().Single(k => k.Kind == "links");
        IReadOnlyList<EnvironmentConfigItem> exported;
        using (RlsScope.Environment(ws.TenantId, development))
        {
            exported = await links.ExportAsync(ws.TenantId, ct);
        }
        var item = exported.Should().ContainSingle().Which;
        item.Key.Should().Be("app/@hr-live/news", "development's link names hr's lane, not its stage");

        // Deployed into production, it points at hr's live stage.
        using (RlsScope.Environment(ws.TenantId, ws.TenantId))
        {
            await links.ApplyAsync(ws.TenantId, item.Key, item.Value, new EnvironmentApplyContext(null), ct);
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            (await db.EnvironmentLinks.IgnoreTenantFilter().AsNoTracking()
                    .Where(l => l.TenantId == ws.TenantId && l.EnvironmentId == ws.TenantId).Select(l => l.TargetEnvironmentId).ToListAsync(ct))
                .Should().Equal(hrLive);
            (await links.ExportAsync(ws.TenantId, ct)).Select(i => i.Key).Should().Equal("app/@hr-live/news");
        }
    }
}
