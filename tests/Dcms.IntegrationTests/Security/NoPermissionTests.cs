using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Dcms.IntegrationTests.Environments;
using Dcms.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dcms.IntegrationTests.Security;

/// <summary>A member of a workspace whose roles grant nothing is refused by every route that changes something, and by every app's.</summary>
[Collection(AdminApiCollection.Name)]
public class NoPermissionTests(AdminApiFixture fixture)
{
    // A person's own: their account, tokens, notifications, saved table views and menu, and an invitation, which comes before a membership.
    private static readonly string[] Own = [
        "DELETE /api/admin/me", "POST /api/admin/me/agent-tokens", "POST /api/admin/invitations/accept",
        "POST /api/admin/notifications/{id:guid}/read", "POST /api/admin/notifications/{id:guid}/dismiss", "POST /api/admin/notifications/read-all",
        "POST /api/admin/views/", "PUT /api/admin/views/default",
        "PUT /api/admin/navigation/layout",
    ];

    [DockerFact]
    public async Task A_member_without_permissions_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        Guid production;
        var (slug, member) = ("np-" + Guid.NewGuid().ToString("N")[..8], Guid.NewGuid());
        using (var create = new HttpRequestMessage(HttpMethod.Post, "/api/admin/tenants"))
        {
            create.Headers.Add("X-Test-Sub", Guid.NewGuid().ToString());
            create.Headers.Add("X-Test-Roles", "SuperAdmin");
            create.Content = JsonContent.Create(new { slug, name = slug, ownerUserId = Guid.NewGuid(), ownerEmail = $"{slug}@dcms.test" });
            (await client.SendAsync(create, ct)).EnsureSuccessStatusCode();
        }
        // One app of every plugin, at its own id: an app's routes answer "no such app" without one.
        async Task<HttpResponseMessage> AsAdminAsync(HttpMethod method, string path, object? body)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Add("X-Test-Sub", Guid.NewGuid().ToString());
            req.Headers.Add("X-Test-Roles", "SuperAdmin");
            EnvironmentTarget.Apply(req, slug);
            if (body is not null) req.Content = JsonContent.Create(body);
            return await client.SendAsync(req, ct);
        }
        var plugins = (await (await AsAdminAsync(HttpMethod.Get, "/api/admin/plugins/catalog", null)).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct))
            .EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToList();
        var installed = new List<string>();
        foreach (var id in plugins)
        {
            // Those that need settings first (a Facebook page) are left out.
            using var made = await AsAdminAsync(HttpMethod.Post, "/api/admin/plugins/instances", new { pluginId = id, slug = "x-" + id, name = id, config = "{}" });
            if (made.IsSuccessStatusCode) installed.Add(id);
        }
        installed.Should().Contain(["dynamic-apps", "functions", "chat", "user-auth", "websockets", "forms"]);

        await using (var conn = new NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO tenancy.tenant_memberships ("Id", "TenantId", "UserId", "Email", "CreatedAt")
                SELECT gen_random_uuid(), "Id"::uuid, @user, @email, now() FROM tenancy.tenants WHERE "Identifier" = @slug RETURNING "TenantId"
                """;
            insert.Parameters.AddWithValue("user", member);
            insert.Parameters.AddWithValue("email", $"{member:N}@dcms.test");
            insert.Parameters.AddWithValue("slug", slug);
            production = (Guid)(await insert.ExecuteScalarAsync(ct))!; // a workspace's production has its own id
        }

        var open = new List<string>();
        foreach (var endpoint in fixture.Factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            var pattern = "/" + endpoint.RoutePattern.RawText!.TrimStart('/');
            var app = pattern.StartsWith("/api/admin/plugins/{slug}/", StringComparison.Ordinal);
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Where(m => m is not ("HEAD" or "OPTIONS") && (app || m != "GET")) ?? [])
            foreach (var slugOf in app ? installed : [""])
            {
                if (Own.Contains($"{method} {pattern}")) continue;
                var path = Regex.Replace(pattern.Replace("{slug}", "x-" + slugOf), @"\{[^}]*\}", m => m.Value.Contains(":guid") ? Guid.NewGuid().ToString() : "x");
                // The environment asked about decides who may: a real one, or the answer is that there is none.
                if (path.StartsWith("/api/admin/environments/", StringComparison.Ordinal)) path = Regex.Replace(path, "[0-9a-f-]{36}", production.ToString());
                using var req = new HttpRequestMessage(new HttpMethod(method), path + "?kind=x&key=x&path=x&publisher=x&name=x&uniqueName=x&version=1");
                req.Headers.Add("X-Test-Sub", member.ToString());
                req.Headers.Add("X-Test-Email", $"{member:N}@dcms.test");
                EnvironmentTarget.Apply(req, slug);
                req.Content = new StringContent(path.EndsWith("/policies", StringComparison.Ordinal) || path.EndsWith("/rules", StringComparison.Ordinal) ? "[]" : path.EndsWith("/link-references", StringComparison.Ordinal) ? "{}" : """{"value":"x","kind":"x","key":"x","path":"/x","expression":"x"}""", Encoding.UTF8, "application/json");
                using var res = await client.SendAsync(req, ct);
                if (method == "GET" && (res.StatusCode == HttpStatusCode.BadRequest || pattern.EndsWith("/_data/", StringComparison.Ordinal))) continue; // told nothing; the data sets they may see: none
                // Not found changed nothing either: no such thing, or not for them to know.
                if (res.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)) open.Add($"{(int)res.StatusCode} {method} {pattern} {slugOf}");
            }
        }
        string.Join("\n", open).Should().BeEmpty();
    }
}
