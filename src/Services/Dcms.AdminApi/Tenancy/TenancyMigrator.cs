using Dcms.Shared.Caching;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.Audit;
using Dcms.Shared.Data.Ai;
using Dcms.Shared.Data.Analytics;
using Dcms.Shared.Data.Chat;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.DataProtection;
using Dcms.Shared.Data.DynamicApps;
using Dcms.Shared.Data.Functions;
using Dcms.Shared.Data.UserAuth;
using Dcms.Shared.Data.Edge;
using Dcms.Shared.Data.Forms;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Data.Observability;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Search;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Social;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Data.Visitors;
using Dcms.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

// rls: the migrate job, on the owner connection; it creates the policies rather than meeting them.
/// <summary>
/// Applies every schema change the platform owns: EF migrations for the twelve contexts, the
/// hand-written audit partition DDL, the RLS backstop, the reporting views and the owner-permission
/// backfill.
///
/// <para><b>This is intended to run as a one-shot job, not as part of a service.</b> Invoke it with
/// <c>--migrate-only</c>, which builds the host, runs this, and exits — that is what the deploy
/// pipeline does before rolling any service. Services then start with <c>Tenancy:Migrate=false</c>
/// and never touch DDL.</para>
///
/// <para>The advisory lock below is the belt-and-braces for when they do anyway. Until every
/// environment is on the job, <see cref="TenancyMigrator"/> still calls this at startup, and two
/// instances starting together would otherwise race on DDL — concurrent <c>CREATE TABLE</c> and
/// concurrent inserts into the same <c>__ef_migrations_history</c>. Postgres advisory locks are
/// held by the session rather than the transaction, which is why this opens its own connection
/// and holds it for the duration instead of borrowing a pooled one.</para>
/// </summary>
public static class DcmsMigrationRunner
{
    public static async Task RunAsync(
        IServiceProvider scoped,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken ct)
    {
        var connectionString = configuration.GetConnectionString("Postgres")
                               ?? throw new InvalidOperationException(
                                   "ConnectionStrings:Postgres is required to run migrations.");

        await using var migrationLock = await PostgresAdvisoryLock.AcquireAsync(
            connectionString, PostgresAdvisoryLock.MigrationLockKey, logger, ct);

        await MigrateAllAsync(scoped, configuration, logger, ct);
    }

    private static async Task MigrateAllAsync(
        IServiceProvider scoped,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken ct)
    {
        await MigrateAsync(scoped, scoped.GetRequiredService<TenancyDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<CmsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<MediaDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<SitesDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<AiDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<SearchDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<AnalyticsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<VisitorsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<ChatDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<CommunityDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<FormsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<SocialDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<NotificationsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<JobsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<AppsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<FunctionsDbContext>(), ct);
        await MigrateAsync(scoped, scoped.GetRequiredService<UserAuthDbContext>(), ct);

        // The platform console's role -> permission grants. No tenant column, so it takes no
        // part in RLS; see PlatformDbContext for why that is correct rather than an omission.
        await MigrateAsync(scoped, scoped.GetRequiredService<PlatformDbContext>(), ct);
        await CrossSchemaGrants.ApplyAsync(scoped.GetRequiredService<PlatformDbContext>(), logger, ct);

        // The shared Data Protection key ring. admin-api does not use it — it is bearer-token
        // only — but it owns every schema on this database, and identity must not run DDL of
        // its own now that migrations are a job.
        await MigrateAsync(scoped, scoped.GetRequiredService<DataProtectionDbContext>(), ct);

        // The edge's certificates, ACME account and route overlay. No tenant column on any of
        // them -- see EdgeCertificate for why that is deliberate -- so they take no part in RLS.
        await MigrateAsync(scoped, scoped.GetRequiredService<EdgeDbContext>(), ct);

        var audit = scoped.GetRequiredService<AuditDbContext>();
        await MigrateAsync(scoped, audit, ct);

        // The partitioned table's DDL is hand-written in the migration; this adds what has to
        // be re-checked every startup rather than once: the month partitions ahead of now, and
        // the append-only trigger. Idempotent, and it must run after the migration created the
        // table it partitions.
        await AuditSchemaConfigurator.ApplyAsync(audit, logger, ct);

        logger.LogInformation("All databases migrated.");

        // ADR 0028: ADR 0026's environment tenants become environments of their workspace. After
        // every migration, because it re-keys every schema's rows; before the reporting views,
        // because dropping the old columns drops the view that read them.
        await EnvironmentConversion.ApplyAsync(scoped.GetRequiredService<TenancyDbContext>(), logger, ct);
        // ADR 0046: every environment in a lane; services become lanes of their own.
        await EnvironmentLaneConversion.ApplyAsync(scoped.GetRequiredService<TenancyDbContext>(), logger, ct);

        // Defense-in-depth: apply the RLS backstop once tables exist.
        if (configuration.GetValue("Tenancy:ApplyRls", true))
        {
            var tenancy = scoped.GetRequiredService<TenancyDbContext>();
            await RlsConfigurator.ApplyAsync(tenancy, logger, ct);
        }

        // The platform console's Postgres login. Created without a password by
        // infra/postgres/init/04-platform-role.sh -- that script runs in a bare postgres image
        // with no way to reach Vault -- and closed here, from a process that can. See
        // PlatformRoleConfigurator for why this belongs to admin-api rather than platform-api.
        await PlatformRoleConfigurator.ApplyAsync(
            scoped.GetRequiredService<TenancyDbContext>(),
            configuration[PlatformRoleConfigurator.PasswordConfigKey],
            logger,
            ct);

        // Reporting views for Grafana. After the migrations, because every view reads tables
        // they create; before the backfill, because it changes nothing the backfill depends on
        // and a failure here is logged rather than thrown.
        if (configuration.GetValue("Observability:ApplyViews", true))
        {
            await ObservabilityViewConfigurator.ApplyAsync(
                scoped.GetRequiredService<TenancyDbContext>(),
                logger,
                ct);
        }

        // Last: it records what it grants, so the audit outbox has to exist first.
        await PluginPermissionScoping.ApplyAsync(
            scoped.GetRequiredService<CmsDbContext>(),
            scoped.GetRequiredService<SitesDbContext>(),
            scoped.GetRequiredService<FunctionsDbContext>(),
            logger,
            ct);
        await SiteKeyBackfill.ApplyAsync(
            scoped.GetRequiredService<TenancyDbContext>(),
            scoped.GetRequiredService<SitesDbContext>(),
            scoped.GetRequiredService<CmsDbContext>(),
            scoped.GetRequiredService<IAuditRecorder>(),
            logger,
            ct);
        await OwnerPermissionBackfill.ApplyAsync(
            scoped.GetRequiredService<TenancyDbContext>(),
            scoped.GetRequiredService<CmsDbContext>(),
            scoped.GetRequiredService<IPluginCatalog>(),
            scoped.GetRequiredService<IAuditRecorder>(),
            scoped.GetRequiredService<ICacheService>(),
            logger,
            ct);
    }

    /// <summary>
    /// Migrates one context with no practical command timeout. A migration that backfills a
    /// column touches every row of its table, and on a database with real data that is minutes,
    /// not the 30 seconds an ordinary query gets (apps.records timed out on dev, 2026-10-28).
    /// </summary>
    private static async Task MigrateAsync(IServiceProvider scoped, DbContext context, CancellationToken ct)
    {
        await PluginSchemaGuard.CheckAsync(context, scoped, DateTimeOffset.UtcNow, ct);
        context.Database.SetCommandTimeout(MigrationCommandTimeout);
        await context.Database.MigrateAsync(ct);
    }

    internal static readonly TimeSpan MigrationCommandTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Model-only check that the hand-maintained <c>RlsConfigurator.TenantTables</c> list
    /// still covers every tenant-scoped table. Reads no database, so it is cheap enough to run on
    /// every startup of every instance — which is the point. A tenant table added without an entry
    /// keeps working and keeps passing tests; the only thing that changes is that the backstop
    /// stops covering it. Running this only inside the migration job would move the check away
    /// from the moment somebody adds a table.
    /// </summary>
    public static void AssertRlsCoverage(IServiceProvider scoped, ILogger logger) =>
        RlsConfigurator.AssertCoverage(
            [
                scoped.GetRequiredService<TenancyDbContext>(),
                scoped.GetRequiredService<CmsDbContext>(),
                scoped.GetRequiredService<MediaDbContext>(),
                scoped.GetRequiredService<SitesDbContext>(),
                scoped.GetRequiredService<AiDbContext>(),
                scoped.GetRequiredService<SearchDbContext>(),
                scoped.GetRequiredService<AnalyticsDbContext>(),
                scoped.GetRequiredService<VisitorsDbContext>(),
                scoped.GetRequiredService<ChatDbContext>(),
                scoped.GetRequiredService<CommunityDbContext>(),
                scoped.GetRequiredService<FormsDbContext>(),
                scoped.GetRequiredService<SocialDbContext>(),
                scoped.GetRequiredService<NotificationsDbContext>(),
                scoped.GetRequiredService<JobsDbContext>(),
                scoped.GetRequiredService<AppsDbContext>(),
                scoped.GetRequiredService<FunctionsDbContext>(),
                scoped.GetRequiredService<UserAuthDbContext>(),
                scoped.GetRequiredService<AuditDbContext>(),
                // Listed even though nothing in it is tenant-scoped: the assertion's job is to
                // catch a TenantId nobody registered, and a context it never sees cannot fail it.
                scoped.GetRequiredService<EdgeDbContext>(),
            ],
            logger);
}

/// <summary>
/// Startup hook that runs <see cref="DcmsMigrationRunner"/> when <c>Tenancy:Migrate</c> is set.
///
/// <para>Set <c>Tenancy:Migrate=false</c> everywhere the deploy pipeline runs the migration job
/// (which is everywhere, eventually). The RLS coverage assertion runs either way: it touches no
/// database and it is the guard that catches a tenant table added without a policy.</para>
/// </summary>
public sealed class TenancyMigrator(IServiceProvider services, IConfiguration configuration, ILogger<TenancyMigrator> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();

        DcmsMigrationRunner.AssertRlsCoverage(scope.ServiceProvider, logger);

        if (!configuration.GetValue("Tenancy:Migrate", true))
        {
            logger.LogInformation(
                "Tenancy:Migrate is false; skipping migrations. They are expected to have been applied by the migration job.");
            return;
        }

        await DcmsMigrationRunner.RunAsync(scope.ServiceProvider, configuration, logger, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
