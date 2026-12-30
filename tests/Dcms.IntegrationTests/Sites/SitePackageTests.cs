extern alias AdminApiApp;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Storage.Packages;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Endpoints = AdminApiApp::Dcms.AdminApi.Sites.SitePackageEndpoints;

namespace Dcms.IntegrationTests.Sites;

/// <summary>Adding npm packages to a React site's draft (ADR 0051): what is asked of npm, and what is refused.</summary>
[Collection(AdminApiCollection.Name)]
public sealed class SitePackageTests(AdminApiFixture fixture)
{
    private const string Manifest = """{ "dependencies": { "react": "19.1.0", "react-dom": "19.1.0", "zod": "4.0.0" } }""";

    [DockerFact]
    public async Task A_package_is_resolved_with_its_types_and_malware_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var npm = new NpmStub();
        await using var factory = fixture.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddHttpClient(PackageStore.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => npm);
            s.AddHttpClient(Endpoints.BuilderClient).ConfigurePrimaryHttpMessageHandler(() => npm);
        }));
        using var client = factory.CreateClient();
        var (slug, owner) = ("np-" + Guid.NewGuid().ToString("N")[..8], Guid.NewGuid());
        client.DefaultRequestHeaders.Add("X-Test-Sub", owner.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Email", $"{owner:N}@dcms.test");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "SuperAdmin");
        using (var tenant = await client.PostAsJsonAsync("/api/admin/tenants",
                   new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }, ct))
        {
            tenant.EnsureSuccessStatusCode();
        }
        client.DefaultRequestHeaders.Add("X-Dcms-Tenant", slug);
        var app = await CreateAsync(client, "ReactApp", ct);

        using var added = await ChangeAsync(client, app, Manifest, """[{ "name": "untyped" }]""", ct);
        added.StatusCode.Should().Be(HttpStatusCode.OK, await added.Content.ReadAsStringAsync(ct));
        npm.Locked!["changes"]!.AsArray().Select(c => ((string)c!["name"]!, (bool)c["dev"]!)).Should()
            .Equal(("untyped", false), ("@types/untyped", true));
        var answer = await added.Content.ReadFromJsonAsync<JsonObject>(ct);
        answer!["files"]!.AsObject().Select(f => f.Key).Should().BeEquivalentTo("package.json", "package-lock.json");
        answer["advisories"]!.AsArray().Should().BeEmpty();

        using var typed = await ChangeAsync(client, app, Manifest, """[{ "name": "typed" }]""", ct);
        typed.StatusCode.Should().Be(HttpStatusCode.OK);
        npm.Locked!["changes"]!.AsArray().Should().ContainSingle("it ships its own types");

        npm.Advisories = """{ "untyped": [{ "severity": "high", "title": "Bad", "url": "https://a/1", "vulnerable_versions": "*", "cwe": ["CWE-79"] }] }""";
        using var warned = await ChangeAsync(client, app, Manifest, """[{ "name": "untyped" }]""", ct);
        warned.StatusCode.Should().Be(HttpStatusCode.OK, "an ordinary advisory warns");
        npm.Advisories = npm.Advisories.Replace("CWE-79", "CWE-506");
        await RefusedAsync(client, app, Manifest, """[{ "name": "untyped" }]""", "malware", ct);
        using var removed = await ChangeAsync(client, app, Manifest, """[{ "name": "zod", "remove": true }]""", ct);
        removed.StatusCode.Should().Be(HttpStatusCode.OK, "removing is how a site gets rid of one");

        npm.Advisories = null;
        using var unchecked_ = await ChangeAsync(client, app, Manifest, """[{ "name": "untyped" }]""", ct);
        (await unchecked_.Content.ReadFromJsonAsync<JsonObject>(ct))!["advisories"].Should().BeNull("npm did not answer, which is not the same as none");

        await RefusedAsync(client, app, Manifest, """[{ "name": "react", "remove": true }]""", "cannot be removed", ct);
        await RefusedAsync(client, app, """{ "dependencies": { "@angular/core": "21.2.28", "rxjs": "7.8.2" } }""", """[{ "name": "rxjs", "remove": true }]""", "cannot be removed", ct);
        await RefusedAsync(client, app, Manifest, """[{ "name": "nowhere" }]""", "There is no npm package", ct);
        await RefusedAsync(client, app, Manifest, """[{ "name": "typed", "version": "git+https://example.com/x.git" }]""", "not a version", ct);

        var visual = await CreateAsync(client, "ReactBuilder", ct);
        await RefusedAsync(client, visual, Manifest, """[{ "name": "zod", "remove": true }]""", "cannot be removed", ct);
        var page = await CreateAsync(client, "StaticPrerender", ct);
        await RefusedAsync(client, page, Manifest, """[{ "name": "typed" }]""", "Only code sites", ct);

        using var pnpm = await client.PostAsJsonAsync($"/api/admin/sites/{app}/packages", new
        {
            files = new Dictionary<string, string> { ["package.json"] = Manifest, ["pnpm-lock.yaml"] = "" },
            changes = new[] { new { name = "typed" } },
        }, ct);
        (await pnpm.Content.ReadAsStringAsync(ct)).Should().Contain("pnpm-lock.yaml");

        var info = await client.GetFromJsonAsync<JsonObject>($"/api/admin/sites/{app}/packages/info?name=typed", ct);
        ((string?)info!["version"]).Should().Be("1.0.0");
        ((long?)info["weekly"]).Should().Be(1234);

        // What the editor reads in the browser: only what comes from the registry with a strong hash.
        var strong = "sha512-" + Convert.ToBase64String(new byte[64]);
        using var installed = await client.PostAsJsonAsync($"/api/admin/sites/{app}/packages/installed", new
        {
            files = new Dictionary<string, string>
            {
                ["package.json"] = Manifest,
                ["package-lock.json"] = $$"""
                    { "lockfileVersion": 3, "packages": { "": {},
                      "node_modules/typed": { "version": "1.0.0", "resolved": "https://registry.npmjs.org/typed/-/typed-1.0.0.tgz", "integrity": "{{strong}}" },
                      "node_modules/inside": { "version": "1.0.0", "resolved": "https://10.0.0.1/inside.tgz", "integrity": "{{strong}}" },
                      "node_modules/react": { "version": "19.0.0", "resolved": "https://registry.npmjs.org/react/-/react-19.0.0.tgz", "integrity": "{{strong}}" } } }
                    """,
            },
        }, ct);
        (await installed.Content.ReadFromJsonAsync<JsonObject>(ct))!["packages"]!.AsArray().Select(p => (string)p!["path"]!).Should().Equal("node_modules/typed");
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, Guid site, string manifest, string changes, CancellationToken ct) =>
        client.PostAsJsonAsync($"/api/admin/sites/{site}/packages", new JsonObject
        {
            ["files"] = new JsonObject { ["package.json"] = manifest },
            ["changes"] = JsonNode.Parse(changes),
        }, ct);

    private static async Task RefusedAsync(HttpClient client, Guid site, string manifest, string changes, string why, CancellationToken ct)
    {
        using var response = await ChangeAsync(client, site, manifest, changes, ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(ct)).Should().Contain(why);
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string mode, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/admin/sites", new { name = $"Packages {mode}", renderMode = mode }, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
    }

    /// <summary>The npm registry and site-builder's lock endpoint.</summary>
    private sealed class NpmStub : HttpMessageHandler
    {
        public string? Advisories { get; set; } = "{}";
        public JsonObject? Locked { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (path == "/packages/lock")
            {
                Locked = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                return Json("""{ "manifest": "{}", "lockfile": "{\"packages\":{\"node_modules/untyped\":{\"version\":\"1.0.0\"}}}" }""");
            }
            return path switch
            {
                "/-/npm/v1/security/advisories/bulk" => Advisories is null ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json(Advisories),
                "/-/v1/search" => Json("""{ "objects": [{ "downloads": { "weekly": 1234 }, "package": { "name": "typed", "version": "1.0.0", "date": "2026-11-01T00:00:00Z" } }] }"""),
                "/typed/latest" => Json("""{ "name": "typed", "version": "1.0.0", "exports": { ".": { "import": { "types": "./index.d.ts" } } } }"""),
                "/untyped/latest" => Json("""{ "name": "untyped", "version": "1.0.0" }"""),
                "/@types/untyped/latest" => Json("""{ "name": "@types/untyped", "version": "1.0.0" }"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
