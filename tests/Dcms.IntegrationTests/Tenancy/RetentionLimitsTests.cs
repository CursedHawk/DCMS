extern alias JobsWorkerApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using AnalyticsRetention = JobsWorkerApp::Dcms.AdminApi.Analytics.AnalyticsRetentionWorker;

namespace Dcms.IntegrationTests.Tenancy;

/// <summary>
/// Per-workspace retention (ADR 0043): the analytics sweep holds each workspace to its own days,
/// read from tenancy.tenants in the delete itself (whose "Id" is text, the events' a uuid).
/// </summary>
[Collection(AdminApiCollection.Name)]
public class RetentionLimitsTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task Analytics_events_are_kept_for_each_workspaces_own_days()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var shorter = await WorkspaceAsync(client, ct);
        var standard = await WorkspaceAsync(client, ct);
        await using (var conn = new NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using (var limit = new NpgsqlCommand("""UPDATE tenancy.tenants SET "Limits" = '{"retention.analyticsDays": 7}'::jsonb WHERE "Id" = @id""", conn))
            {
                limit.Parameters.AddWithValue("id", shorter.ToString());
                (await limit.ExecuteNonQueryAsync(ct)).Should().Be(1);
            }
            foreach (var id in new[] { shorter, standard })
            {
                await using var evt = new NpgsqlCommand("""
                    INSERT INTO analytics.events ("TenantId", "OccurredAt", "Type", "Path", "PropsJson")
                    VALUES (@id, now() - interval '10 days', 'pageview', '/', '{}')
                    """, conn);
                evt.Parameters.AddWithValue("id", id);
                await evt.ExecuteNonQueryAsync(ct);
            }
        }

        await ActivatorUtilities.CreateInstance<AnalyticsRetention>(fixture.Worker.Services).RunOnceAsync(ct);

        (await EventsAsync(shorter, ct)).Should().Be(0, "this workspace keeps events for 7 days");
        (await EventsAsync(standard, ct)).Should().Be(1, "the default is 90 days");
    }

    private static async Task<Guid> WorkspaceAsync(HttpClient client, CancellationToken ct)
    {
        var slug = "ret-" + Guid.NewGuid().ToString("N")[..8];
        var owner = Guid.NewGuid();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/tenants")
        {
            Content = JsonContent.Create(new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }),
        };
        req.Headers.Add("X-Test-Sub", Guid.NewGuid().ToString());
        req.Headers.Add("X-Test-Roles", "SuperAdmin");
        var res = await client.SendAsync(req, ct);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync(ct));
        return (await res.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();
    }

    private async Task<long> EventsAsync(Guid tenant, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.PostgresConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""SELECT count(*) FROM analytics.events WHERE "TenantId" = @id""", conn);
        cmd.Parameters.AddWithValue("id", tenant);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
