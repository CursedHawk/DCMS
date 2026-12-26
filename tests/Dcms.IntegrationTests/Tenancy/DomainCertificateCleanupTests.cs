using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Data.Edge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Tenancy;

/// <summary>
/// A certificate goes with its domain. Left behind it is renewed for ever, and whoever claims the
/// hostname next is served the last owner's.
/// </summary>
[Collection(AdminApiCollection.Name)]
public class DomainCertificateCleanupTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task Removing_a_domain_or_its_workspace_removes_the_certificate_of_a_verified_hostname_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = fixture.Factory.CreateClient();
        var owner = Guid.NewGuid();
        var slug = "certs-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = await SendAsync(client, HttpMethod.Post, "/api/admin/tenants", owner, null,
            new { slug, name = slug, ownerUserId = owner, ownerEmail = "o@dcms.test" }, ct);
        async Task<(Guid Id, string Host)> DomainAsync(string name, bool verify)
        {
            var hostname = $"{name}.{slug}.example";
            var id = (await SendAsync(client, HttpMethod.Post, "/api/admin/domains", owner, slug, new { hostname }, ct)).GetProperty("id").GetGuid();
            if (verify) await SendAsync(client, HttpMethod.Post, $"/api/admin/domains/{id}/verify", owner, slug, null, ct);
            await EdgeAsync(async edge =>
            {
                edge.Certificates.Add(new EdgeCertificate { Hostname = hostname, NotAfter = DateTimeOffset.UtcNow.AddDays(60) });
                await edge.SaveChangesAsync(ct);
                return true;
            });
            return (id, hostname);
        }
        Task<bool> HasAsync(string host) => EdgeAsync(edge => edge.Certificates.AnyAsync(c => c.Hostname == host, ct));

        var removed = await DomainAsync("removed", verify: true);
        var claimed = await DomainAsync("not-theirs", verify: false); // as if the name were the platform's own
        var kept = await DomainAsync("kept", verify: true);
        foreach (var id in new[] { removed.Id, claimed.Id })
        {
            await SendAsync(client, HttpMethod.Delete, $"/api/admin/domains/{id}", owner, slug, null, ct);
        }

        (await HasAsync(removed.Host)).Should().BeFalse();
        (await HasAsync(claimed.Host)).Should().BeTrue("they never proved it was theirs");
        (await HasAsync(kept.Host)).Should().BeTrue();

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantDeleter>().DeleteAsync(tenant.GetProperty("tenantId").GetGuid(), ct);
        }
        (await HasAsync(kept.Host)).Should().BeFalse();
        (await HasAsync(claimed.Host)).Should().BeTrue();
    }

    private async Task<T> EdgeAsync<T>(Func<EdgeDbContext, Task<T>> work)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<EdgeDbContext>());
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string url, Guid sub, string? slug, object? body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Test-Sub", sub.ToString());
        req.Headers.Add("X-Test-Email", $"{sub:N}@dcms.test");
        if (slug is null) req.Headers.Add("X-Test-Roles", "SuperAdmin");
        else req.Headers.Add("X-Dcms-Tenant", slug);
        if (body is not null) req.Content = JsonContent.Create(body);
        var res = await client.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        res.IsSuccessStatusCode.Should().BeTrue($"{method} {url}: {res.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }
}
