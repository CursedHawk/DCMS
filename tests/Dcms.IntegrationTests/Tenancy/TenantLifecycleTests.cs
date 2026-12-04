extern alias JobsWorkerApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PurgeWorker = JobsWorkerApp::Dcms.AdminApi.Tenancy.TenantPurgeWorker;

namespace Dcms.IntegrationTests.Tenancy;

/// <summary>A workspace's lifecycle (ADR 0043): deleted is suspended, restorable, then purged; created from the console with an invited owner.</summary>
[Collection(AdminApiCollection.Name)]
public class TenantLifecycleTests(AdminApiFixture fixture)
{
    private static readonly Guid SuperAdmin = Guid.NewGuid();

    private static HttpRequestMessage Req(HttpMethod method, string url, Guid sub, string? roles = null, string? tenantSlug = null, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (roles is not null) req.Headers.Add("X-Test-Roles", roles);
        if (tenantSlug is not null) req.Headers.Add("X-Dcms-Tenant", tenantSlug);
        if (body is not null) req.Content = JsonContent.Create(body);
        return req;
    }

    private HttpRequestMessage Console(HttpMethod method, string url, object? body = null) => Req(method, url, SuperAdmin, "SuperAdmin", body: body);

    private async Task<(Guid Id, string Slug, Guid Owner)> WorkspaceAsync(HttpClient client, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        var slug = "life-" + Guid.NewGuid().ToString("N")[..8];
        var res = await client.SendAsync(Console(HttpMethod.Post, "/api/admin/tenants",
            new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return ((await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid(), slug, owner);
    }

    private async Task<(string Status, DateTimeOffset? Scheduled)?> RowAsync(Guid id, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""SELECT "Status", "DeletionScheduledAt" FROM tenancy.tenants WHERE "Id" = @id""", conn);
        cmd.Parameters.AddWithValue("id", id.ToString());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return (r.GetFieldValue<object>(0).ToString()!, r.IsDBNull(1) ? null : r.GetFieldValue<DateTimeOffset>(1));
    }

    [DockerFact]
    public async Task A_deleted_workspace_is_suspended_restorable_and_purged_after_the_grace_period()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var (id, slug, owner) = await WorkspaceAsync(client, ct);

        var deleted = await client.SendAsync(Req(HttpMethod.Delete, "/api/admin/tenant", owner, tenantSlug: slug), ct);
        deleted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await deleted.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("purgeAt").GetDateTimeOffset()
            .Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(30), TimeSpan.FromMinutes(5));
        (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", owner, tenantSlug: slug), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "a deleted workspace is suspended at once");
        (await RowAsync(id, ct))!.Value.Scheduled.Should().NotBeNull();

        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/resume"), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "active and due for purge would destroy a workspace in use");
        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/restore"), ct))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(id, ct))!.Value.Scheduled.Should().BeNull();
        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/resume"), ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Get, "/api/admin/roles", owner, tenantSlug: slug), ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Deleted again, from the console, and backdated past the grace period: the next pass purges it.
        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/schedule-deletion"), ct)).EnsureSuccessStatusCode();
        var purge = ActivatorUtilities.CreateInstance<PurgeWorker>(fixture.Worker.Services);
        await purge.RunOnceAsync(ct);
        (await RowAsync(id, ct)).Should().NotBeNull("the grace period has not passed");

        await using (var conn = new NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("""UPDATE tenancy.tenants SET "DeletionScheduledAt" = now() - interval '31 days' WHERE "Id" = @id""", conn);
            cmd.Parameters.AddWithValue("id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        (await purge.RunOnceAsync(ct)).Should().BeGreaterThanOrEqualTo(1);
        (await RowAsync(id, ct)).Should().BeNull();
    }

    [DockerFact]
    public async Task A_console_created_workspace_has_no_members_until_its_invited_owner_accepts()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var slug = "made-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();

        var created = await client.SendAsync(Console(HttpMethod.Post, "/api/admin/platform/tenants",
            new { slug, name = "Made here", ownerEmail = $"{owner:N}@dcms.test" }), ct);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>(ct);
        var id = body.GetProperty("tenantId").GetGuid();
        var link = body.GetProperty("invitationLink").GetString()!;

        (await client.SendAsync(Console(HttpMethod.Post, "/api/admin/platform/tenants",
            new { slug, ownerEmail = "x@dcms.test" }), ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var token = Uri.UnescapeDataString(link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", Guid.NewGuid(), body: new { token }), ct))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "the link is for one address; anyone else holding it is refused");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/admin/invitations/accept", owner, body: new { token }), ct))
            .EnsureSuccessStatusCode();

        var directory = await (await client.SendAsync(Console(HttpMethod.Get, $"/api/admin/tenants/{id}/directory"), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        var member = directory.GetProperty("members").EnumerateArray().Should().ContainSingle().Subject;
        member.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Contain("Owner");

        (await client.SendAsync(Console(HttpMethod.Patch, $"/api/admin/tenants/{id}", new { name = "Renamed" }), ct))
            .EnsureSuccessStatusCode();
        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/transfer", new { userId = Guid.NewGuid() }), ct))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "only a member can be given the workspace");
        (await client.SendAsync(Console(HttpMethod.Post, $"/api/admin/tenants/{id}/transfer", new { userId = owner }), ct))
            .EnsureSuccessStatusCode();
    }
}
