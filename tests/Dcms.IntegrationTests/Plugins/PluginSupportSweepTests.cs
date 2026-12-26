extern alias JobsWorkerApp;
using Dcms.AdminApi.Notifications;
using Dcms.AdminApi.Plugins;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Caching;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>
/// ADR 0047 PV3: the hourly sweep tells an app on an older major that an update is out and that
/// support ends soon; once it has, the app is upgraded unattended, or switched off when it cannot be.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class PluginSupportSweepTests(ContentFlowFixture fixture)
{
    private sealed class Tick(CancellationToken ct) : IJobContext
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public Guid? TenantId => null;
        public Guid? ParentId => null;
        public int Attempt => 1;
        public CancellationToken Cancellation => ct;
        public ValueTask ReportAsync(long done, long? total = null, string? stageKey = null) => ValueTask.CompletedTask;
    }

    [DockerFact]
    public async Task Apps_on_an_older_major_are_warned_then_upgraded_or_switched_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.InstallAsync("forms", "fine", """{"forms":[{"name":"a","fields":[{"name":"m"}]}]}""", ct);
        await app.InstallAsync("forms", "stuck", """{"forms":[{"name":"b","fields":[{"name":"m"}]}]}""", ct);
        var current = fixture.Admin.Services.GetRequiredService<PluginRegistry>().Find("forms")!.Version;

        await PinAsync(app, "fine", ct);
        await PinAsync(app, "stuck", ct, config: """{"forms":"not a list"}""");
        await ReleaseAsync(DateTimeOffset.UtcNow.AddDays(5), ct);

        await SweepAsync(ct);
        var kinds = await KindsAsync(app.TenantId, ct);
        kinds.Should().Contain(NotificationKinds.PluginVersionAvailable);
        kinds.Should().Contain(NotificationKinds.PluginVersionSupportEnding);
        await SweepAsync(ct);
        (await KindsAsync(app.TenantId, ct)).Count.Should().Be(kinds.Count, "a fact is told once");

        await ReleaseAsync(DateTimeOffset.UtcNow.AddMinutes(-1), ct);
        await SweepAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        // The notices come last: an app is upgraded or switched off first, and told about after.
        string[] told = [NotificationKinds.PluginVersionUpgraded, NotificationKinds.PluginVersionDisabled];
        while (DateTime.UtcNow < deadline && told.Except(await KindsAsync(app.TenantId, ct)).Any())
        {
            await Task.Delay(250, ct);
        }
        var state = await StateAsync(app.TenantId, ct);
        state["fine"].Should().Be((current, true, false));
        state["stuck"].Should().Be(("0.9.0", false, true), "its settings do not fit the new version, so it is switched off, data kept");
        (await KindsAsync(app.TenantId, ct)).Should().Contain(told);
    }

    private async Task PinAsync(AppHarness app, string slug, CancellationToken ct, string? config = null)
    {
        using var scope = fixture.Admin.Services.CreateScope();
        var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        using (RlsScope.Tenant(app.TenantId))
        {
            await cms.PluginInstances.IgnoreTenantFilter().Where(p => p.TenantId == app.TenantId && p.Slug == slug)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.PluginVersion, "0.9.0").SetProperty(x => x.ConfigJson, x => config ?? x.ConfigJson), ct);
        }
        await PluginInstanceCache.BumpAsync(scope.ServiceProvider.GetRequiredService<ICacheService>(), app.TenantId, ct);
    }

    private async Task ReleaseAsync(DateTimeOffset ends, CancellationToken ct)
    {
        using var scope = fixture.Admin.Services.CreateScope();
        var platform = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await platform.PluginReleases.Where(r => r.PluginId == "forms" && r.Major == 0).ExecuteDeleteAsync(ct);
        platform.PluginReleases.Add(new PluginRelease
        {
            PluginId = "forms", Version = "0.9.0", Minor = 9, Sha256 = new string('a', 64), ObjectKey = "forms/0.9.0/x.zip", SupportEndsAt = ends,
        });
        await platform.SaveChangesAsync(ct);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var scope = fixture.Worker.Services.CreateScope();
        await ActivatorUtilities.CreateInstance<JobsWorkerApp::Dcms.AdminApi.Plugins.PluginSupportSweep>(scope.ServiceProvider).RunAsync(new RecurringTick(0), new Tick(ct));
    }

    private async Task<List<string>> KindsAsync(Guid tenantId, CancellationToken ct)
    {
        using var scope = fixture.Admin.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        using (RlsScope.Platform())
        {
            return await db.Notifications.IgnoreTenantFilter().Where(n => n.TenantId == tenantId && n.Kind.StartsWith("plugin.version."))
                .Select(n => n.Kind).ToListAsync(ct);
        }
    }

    private async Task<Dictionary<string, (string Version, bool Enabled, bool ForUpgrade)>> StateAsync(Guid tenantId, CancellationToken ct)
    {
        using var scope = fixture.Admin.Services.CreateScope();
        var cms = scope.ServiceProvider.GetRequiredService<CmsDbContext>();
        using (RlsScope.Platform())
        {
            return await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking().Where(p => p.TenantId == tenantId)
                .ToDictionaryAsync(p => p.Slug, p => (p.PluginVersion, p.Enabled, p.DisabledForUpgrade), ct);
        }
    }
}
