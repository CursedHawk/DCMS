extern alias AdminApiApp;
using AdminApiApp::Dcms.AdminApi.Tenancy;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Plugins;

/// <summary>ADR 0047 PV4: a migration that drops what an older plugin version reads waits until none does.</summary>
[Collection(ContentFlowCollection.Name)]
public sealed class PluginSchemaGuardTests(ContentFlowFixture fixture)
{
    public sealed class GuardContext(DbContextOptions<GuardContext> options) : DbContext(options);

    [DbContext(typeof(GuardContext)), Migration("20260101000000_Base")]
    public sealed class Base : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
    }

    [DbContext(typeof(GuardContext)), Migration("20260102000000_DropOldForms"), DropsPluginSchema("forms", "99.0.0")]
    public sealed class DropOldForms : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
    }

    [DockerFact]
    public async Task A_contracting_migration_is_refused_while_apps_are_pinned_below_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = await AppHarness.CreateAsync(fixture, ct);
        await app.InstallAsync("forms", "guarded", """{"forms":[]}""", ct);

        var options = new DbContextOptionsBuilder<GuardContext>()
            .UseNpgsql(fixture.PostgresConnectionString, o => o.MigrationsHistoryTable("guard_history_" + Guid.NewGuid().ToString("N")[..8]))
            .Options;
        await using var context = new GuardContext(options);
        await context.GetService<IMigrator>().MigrateAsync("20260101000000_Base", cancellationToken: ct);

        using var scope = fixture.Admin.Services.CreateScope();
        var refused = () => PluginSchemaGuard.CheckAsync(context, scope.ServiceProvider, DateTimeOffset.UtcNow, ct);
        (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("20260102000000_DropOldForms");
    }
}
