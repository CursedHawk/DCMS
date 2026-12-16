using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.AdminApi.Plugins;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Caching;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Messaging.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// ADR 0047 PV2: an app behind the plugin version the platform runs is planned, then upgraded by a
/// job; one switched off at the end of support stays off until then, whatever availability does.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class PluginUpgradeTests(ContentFlowFixture fixture)
{
    [DockerFact]
    public async Task An_app_behind_is_planned_and_upgraded_and_comes_back_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.InstallAsync("forms", "contact", """{"forms":[{"name":"hello","fields":[{"name":"message"}]}]}""", ct);
        var current = fixture.Admin.Services.GetRequiredService<PluginRegistry>().Find("forms")!.Version;
        Guid id;
        using (var scope = fixture.Admin.Services.CreateScope())
        {
            var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
            using (RlsScope.Tenant(app.TenantId))
            {
                id = await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.TenantId == app.TenantId && p.Slug == "contact").Select(p => p.Id).SingleAsync(ct);
                // Switched off at the end of support, and also by the platform: availability must not bring it back.
                await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.Id == id).ExecuteUpdateAsync(p => p
                    .SetProperty(x => x.PluginVersion, "0.9.0").SetProperty(x => x.Enabled, false)
                    .SetProperty(x => x.DisabledForUpgrade, true).SetProperty(x => x.DisabledByPlatform, true), ct);
            }
            await PluginInstanceCache.BumpAsync(scope.ServiceProvider.GetRequiredService<ICacheService>(), app.TenantId, ct);
            await ReconcileAsync(app.TenantId, ct);
        }
        (await StateAsync(id, ct)).Should().Be(("0.9.0", false, true), "availability leaves an app switched off for its version alone");

        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/plugins/instances/{id}/enable", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "it comes back by its upgrade");

        var plan = await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/plugins/instances/{id}/upgrade", app.Owner, app.Tenant), ct))
            .Content.ReadFromJsonAsync<JsonElement>(ct);
        plan.GetProperty("needed").GetBoolean().Should().BeTrue();
        plan.GetProperty("from").GetString().Should().Be("0.9.0");
        plan.GetProperty("to").GetString().Should().Be(current);
        plan.GetProperty("problems").GetArrayLength().Should().Be(0);

        var started = await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/plugins/instances/{id}/upgrade", app.Owner, app.Tenant), ct);
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
        var jobId = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("jobId").GetGuid();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        string? status = null;
        while (DateTime.UtcNow < deadline)
        {
            var job = await (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Get, $"/api/admin/jobs/{jobId}", app.Owner, app.Tenant), ct))
                .Content.ReadFromJsonAsync<JsonElement>(ct);
            status = job.GetProperty("job").GetProperty("status").GetString();
            if (status is "Succeeded" or "Failed" or "Canceled") break;
            await Task.Delay(250, ct);
        }
        status.Should().Be("Succeeded");
        (await StateAsync(id, ct)).Should().Be((current, false, false), "the platform also switched it off: availability decides");
        await ReconcileAsync(app.TenantId, ct);
        (await StateAsync(id, ct)).Should().Be((current, true, false));

        (await app.Admin.SendAsync(AppHarness.Req(HttpMethod.Post, $"/api/admin/plugins/instances/{id}/upgrade", app.Owner, app.Tenant), ct))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "it already runs the current version");
    }

    private async Task ReconcileAsync(Guid tenantId, CancellationToken ct)
    {
        await fixture.Admin.Services.GetRequiredService<PlatformSettingsRefresher>().ReloadAsync(ct);
        fixture.Admin.Services.GetRequiredService<IPlatformSettings>().LoadedAt.Should().NotBeNull();
        using var scope = fixture.Admin.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PluginAvailability>().ReconcileAsync(tenantId, ct);
    }

    private async Task<(string Version, bool Enabled, bool ForUpgrade)> StateAsync(Guid id, CancellationToken ct)
    {
        using var scope = fixture.Admin.Services.CreateScope();
        var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        using (RlsScope.Platform())
        {
            var p = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking().SingleAsync(x => x.Id == id, ct);
            return (p.PluginVersion, p.Enabled, p.DisabledForUpgrade);
        }
    }
}
