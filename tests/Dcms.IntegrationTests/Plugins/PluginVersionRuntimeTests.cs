using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Runtime.Loader;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.PluginSdk.Runtime.Hosting;
using Dcms.PluginSdk.Runtime.Versions;
using Dcms.Shared.Caching;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// ADR 0047: an app pinned to an older major is served by that build, loaded from its released
/// package beside the current one; a build that cannot be had fails only its own apps.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class PluginVersionRuntimeTests(ContentFlowFixture fixture)
{
    [DockerFact]
    public async Task An_app_on_an_older_major_runs_that_build_and_a_broken_build_fails_only_its_apps()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.InstallAsync("forms", "contact", """{"forms":[{"name":"hello","fields":[{"name":"message","required":true}]}]}""", ct);
        await app.InstallAsync("visitor-auth", "members", "{}", ct);

        // forms 0.9.0: a real package (this build's files), released as an older major.
        // visitor-auth 0.5.0: recorded with a hash its package does not have.
        using (var scope = fixture.Admin.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var platform = sp.GetRequiredService<PlatformDbContext>();
            await platform.PluginReleases.Where(r => r.Major == 0 && (r.PluginId == "forms" || r.PluginId == "visitor-auth")).ExecuteDeleteAsync(ct);
            var package = PluginPackages.Build(sp.GetRequiredService<PluginRegistry>().FindPlugin("forms")!, installed: false);
            var sha = PluginPackages.Sha256(package);
            var storage = sp.GetRequiredService<IObjectStorage>();
            await storage.PutAsync("dcms-plugins", $"forms/0.9.0/{sha}.zip", new MemoryStream(package), package.Length, "application/zip", ct);
            await storage.PutAsync("dcms-plugins", "visitor-auth/0.5.0/bad.zip", new MemoryStream(package), package.Length, "application/zip", ct);
            platform.PluginReleases.Add(new PluginRelease
            {
                PluginId = "forms", Version = "0.9.0", Minor = 9, Sha256 = sha, ObjectKey = $"forms/0.9.0/{sha}.zip", Size = package.Length,
            });
            platform.PluginReleases.Add(new PluginRelease
            {
                PluginId = "visitor-auth", Version = "0.5.0", Minor = 5, Sha256 = new string('0', 64), ObjectKey = "visitor-auth/0.5.0/bad.zip", Size = package.Length,
            });
            await platform.SaveChangesAsync(ct);

            var cms = sp.GetRequiredService<CmsDbContext>();
            using (RlsScope.Tenant(app.TenantId))
            {
                await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.TenantId == app.TenantId && p.Slug == "contact")
                    .ExecuteUpdateAsync(p => p.SetProperty(x => x.PluginVersion, "0.9.0"), ct);
                await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.TenantId == app.TenantId && p.Slug == "members")
                    .ExecuteUpdateAsync(p => p.SetProperty(x => x.PluginVersion, "0.5.0"), ct);
            }
            await PluginInstanceCache.BumpAsync(sp.GetRequiredService<ICacheService>(), app.TenantId, ct);
        }

        var posted = await app.SiteAsync(HttpMethod.Post, "/api/contact/forms/hello", ct, new { message = "from the older build" });
        posted.IsSuccessStatusCode.Should().BeTrue(await posted.Content.ReadAsStringAsync(ct));
        var loaded = fixture.Content.Services.GetRequiredService<PluginVersionHost>().Loaded.Should().ContainSingle(r => r.Plugin.Manifest.Id == "forms").Subject;
        loaded.Version.Should().Be("0.9.0");
        AssemblyLoadContext.GetLoadContext(loaded.Plugin.GetType().Assembly).Should().NotBe(AssemblyLoadContext.Default,
            "the older build is its own load, not the compiled-in one");

        // The console is told which build serves the app, to load that build's screens.
        var ui = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, "/api/admin/plugin-ui", app.Owner, app.Tenant), ct);
        var forms = (await ui.Content.ReadFromJsonAsync<JsonElement>(ct)).EnumerateArray().Single(p => p.GetProperty("pluginId").GetString() == "forms");
        var contact = forms.GetProperty("instances").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "contact");
        contact.GetProperty("build").GetString().Should().Be("0.9.0");
        forms.GetProperty("versions").EnumerateArray().Should().ContainSingle(v => v.GetProperty("version").GetString() == "0.9.0");

        var refused = await app.SiteAsync(HttpMethod.Post, "/api/members/login", ct, new { email = "a@b.test", password = "x" });
        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("plugin_version_unavailable");
    }
}
