using Dcms.AdminApi.Plugins;
using Dcms.IntegrationTests.Tenancy;
using Dcms.PluginSdk.Runtime;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>ADR 0047: every plugin version the platform runs is packaged once, and a new major starts its predecessor's support window.</summary>
[Collection(AdminApiCollection.Name)]
public class PluginReleaseTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task Every_running_version_is_released_once_and_a_new_major_starts_the_old_ones_window()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<PlatformDbContext>();
        var registry = services.GetRequiredService<PluginRegistry>();
        var storage = services.GetRequiredService<IObjectStorage>();

        // An older major of forms, recorded before this one ran.
        await db.PluginReleases.Where(r => r.PluginId == "forms").ExecuteDeleteAsync(ct);
        db.PluginReleases.Add(new PluginRelease
        {
            PluginId = "forms", Version = "0.9.0", Major = 0, Minor = 9, Patch = 0, Sha256 = new string('0', 64), ObjectKey = "forms/0.9.0/x.zip",
        });
        await db.SaveChangesAsync(ct);

        await services.GetRequiredService<PluginReleases>().PublishAsync(ct);

        var releases = await db.PluginReleases.AsNoTracking().ToListAsync(ct);
        foreach (var plugin in registry.Plugins)
        {
            var release = Assert.Single(releases, r => r.PluginId == plugin.Manifest.Id && r.Version == plugin.Manifest.Version);
            Assert.Null(release.SupportEndsAt);
            var stored = await storage.StatAsync("dcms-plugins", release.ObjectKey, ct);
            Assert.Equal(release.Size, stored?.Size);
        }
        var old = Assert.Single(releases, r => r.PluginId == "forms" && r.Version == "0.9.0");
        Assert.NotNull(old.SupportEndsAt);
        Assert.InRange(old.SupportEndsAt!.Value, DateTimeOffset.UtcNow.AddDays(89), DateTimeOffset.UtcNow.AddDays(91));

        // Written once: the next pass records nothing.
        Assert.Equal(0, await services.GetRequiredService<PluginReleases>().PublishAsync(ct));
    }
}
