extern alias JobsWorkerApp;

using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using EnvironmentLock = JobsWorkerApp::Dcms.AdminApi.Environments.EnvironmentLock;
using PluginUpgradeJob = JobsWorkerApp::Dcms.AdminApi.Plugins.PluginUpgradeJob;

namespace Dcms.IntegrationTests.Environments;

[Collection(AdminApiCollection.Name)]
public class EnvironmentLockTests(AdminApiFixture fixture)
{
    [DockerFact]
    public async Task A_deployment_waits_for_the_one_ahead_longer_than_a_statement_may_take()
    {
        var ct = TestContext.Current.CancellationToken;
        var environment = Guid.NewGuid();
        using var one = fixture.Factory.Services.CreateScope();
        using var two = fixture.Factory.Services.CreateScope();
        var ahead = one.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var behind = two.ServiceProvider.GetRequiredService<TenancyDbContext>();
        behind.Database.SetCommandTimeout(1); // the usual limit is 30 seconds
        var holding = new TaskCompletionSource();
        var order = new List<string>();

        var first = EnvironmentLock.RunAsync(ahead, environment, ct, async () =>
        {
            holding.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            order.Add("first");
            return true;
        });
        await holding.Task;
        await EnvironmentLock.RunAsync(behind, environment, ct, () =>
        {
            order.Add("second");
            return Task.FromResult(true);
        });
        await first;

        order.Should().Equal("first", "second");
        behind.Database.GetCommandTimeout().Should().Be(1, "only the wait is unlimited");
    }

    /// <summary>An unattended upgrade that fails switches the app off; an outage is not the upgrade's failure.</summary>
    [DockerFact]
    public void An_outage_is_told_from_an_upgrade_that_does_not_work()
    {
        PluginUpgradeJob.IsPassing(new DbUpdateException("x", new Npgsql.NpgsqlException("x", new TimeoutException()))).Should().BeTrue();
        PluginUpgradeJob.IsPassing(new HttpRequestException()).Should().BeTrue();
        PluginUpgradeJob.IsPassing(new InvalidOperationException("the plugin's own upgrade step")).Should().BeFalse();
        PluginUpgradeJob.IsPassing(new DbUpdateException("x", new Npgsql.PostgresException("refused", "ERROR", "ERROR", "23505"))).Should().BeFalse();
    }
}
