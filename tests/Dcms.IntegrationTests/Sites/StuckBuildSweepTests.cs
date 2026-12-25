extern alias JobsWorkerApp;

using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sweep = JobsWorkerApp::Dcms.AdminApi.Sites.StuckBuildSweep;

namespace Dcms.IntegrationTests.Sites;

[Collection(AdminApiCollection.Name)]
public sealed class StuckBuildSweepTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task A_build_nobody_finished_is_failed_and_one_still_in_time_is_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();
        using var scope = fixture.Worker.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SitesDbContext>();
        using var rls = RlsScope.Tenant(tenant);
        var site = new Site { Id = Guid.NewGuid(), TenantId = tenant, Name = "stuck" };
        SiteBuild Build(SiteBuildStatus status, int hours) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenant, SiteId = site.Id, Status = status, CreatedAt = DateTimeOffset.UtcNow.AddHours(-hours),
        };
        var (dead, lost, running, waiting) = (Build(SiteBuildStatus.Building, 2), Build(SiteBuildStatus.Queued, 4),
            Build(SiteBuildStatus.Building, 0), Build(SiteBuildStatus.Queued, 2));
        db.Sites.Add(site);
        db.Builds.AddRange(dead, lost, running, waiting);
        await db.SaveChangesAsync(ct);

        var bus = new Bus();
        await ActivatorUtilities.CreateInstance<Sweep>(fixture.Worker.Services, bus).RunOnceAsync(ct);

        var after = await db.Builds.IgnoreQueryFilters().AsNoTracking().Where(b => b.SiteId == site.Id).ToDictionaryAsync(b => b.Id, b => b.Status, ct);
        (after[dead.Id], after[lost.Id], after[running.Id], after[waiting.Id]).Should().Be(
            (SiteBuildStatus.Failed, SiteBuildStatus.Failed, SiteBuildStatus.Building, SiteBuildStatus.Queued));
        bus.Failed.Where(e => e.SiteId == site.Id).Select(e => e.BuildId).Should().BeEquivalentTo([dead.Id, lost.Id], "its people are told");
    }

    private sealed class Bus : IEventPublisher
    {
        public List<SiteBuildFailed> Failed { get; } = [];

        public ValueTask PublishAsync<T>(string subject, T @event, CancellationToken ct = default, string? messageId = null)
            where T : IDcmsEvent
        {
            if (@event is SiteBuildFailed failed) Failed.Add(failed);
            return ValueTask.CompletedTask;
        }
    }
}
