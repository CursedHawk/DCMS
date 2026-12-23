extern alias JobsWorkerApp;
extern alias AdminApiApp;
using Dcms.IntegrationTests.Social;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Minio;
using Minio.DataModel.Args;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using Testcontainers.PostgreSql;
using Testcontainers.Minio;
using Testcontainers.Redis;
using Testcontainers.Nats;

namespace Dcms.IntegrationTests.Tenancy;

/// <summary>
/// Boots admin-api against throwaway Postgres + Redis + NATS containers, with
/// authentication replaced by a header-driven test scheme. Domain verification
/// auto-passes (Domains:AutoVerify). The TENANCY JetStream stream is created so
/// event publishing succeeds.
/// </summary>
public sealed class AdminApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = TestPostgres.Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7").Build();

    private readonly NatsContainer _nats = new NatsBuilder("nats:2.11").WithCommand("--jetstream").Build();

    /// <summary>
    /// Object storage, needed by anything that ingests media — including the Meta feed sync,
    /// which mirrors CDN images through the very same pipeline as an admin upload.
    /// </summary>
    private readonly MinioContainer _minio = TestMinio.Build();

    private const string MediaBucket = "dcms-media-test";

    public WebApplicationFactory<AdminApiApp::Program> Factory { get; private set; } = null!;

    /// <summary>
    /// jobs-worker on the same containers (ADR 0036): admin-api runs no background work, so the
    /// outboxes, event consumers, sweeps and plugin workers a test relies on run here.
    /// </summary>
    public WebApplicationFactory<JobsWorkerApp::Program> Worker { get; private set; } = null!;

    /// <summary>
    /// A jobs-worker of a test's own, started: what a test that used to run admin-api in the
    /// "all" role with a job lane on now pairs with <see cref="Factory"/>, which takes its requests.
    /// The caller disposes it.
    /// </summary>
    public WebApplicationFactory<JobsWorkerApp::Program> StartWorker(Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder> configure)
    {
        var worker = Worker.WithWebHostBuilder(configure);
        _ = worker.Services;
        return worker;
    }

    /// <summary>
    /// In-process stub of the Meta Graph API. Started before admin-api so its dynamic URL can
    /// be handed to the app as Social:OverrideBaseUrl — the app has to be told where Meta is at
    /// construction time, which is why this lives on the fixture rather than in a test.
    /// Inert unless a test drives it.
    /// </summary>
    public MetaStubServer MetaStub { get; private set; } = null!;

    /// <summary>In-process stub of the YouTube Data API, for the YouTube plugin's sync.</summary>
    public Dcms.IntegrationTests.Plugins.YouTubeStubServer YouTubeStub { get; private set; } = null!;

    /// <summary>In-process stub of the Drive v3 API, for the Google Drive import.</summary>
    public Dcms.IntegrationTests.Media.DriveStubServer DriveStub { get; private set; } = null!;

    /// <summary>Raw Postgres connection string (as the owner) — used by the RLS isolation test.</summary>
    public string PostgresConnectionString => _postgres.GetConnectionString();

    /// <summary>For a second service on the same stack (platform-api in its settings tests).</summary>
    public string RedisConnectionString => _redis.GetConnectionString();

    public string NatsUrl => _nats.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), _nats.StartAsync(), _minio.StartAsync());

        var minioEndpoint = $"{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}";
        var minioClient = new MinioClient()
            .WithEndpoint(minioEndpoint)
            .WithCredentials(_minio.GetAccessKey(), _minio.GetSecretKey())
            .Build();
        await minioClient.MakeBucketAsync(new MakeBucketArgs().WithBucket(MediaBucket));
        // As infra/minio/init.sh makes them: sites, solution packages (ADR 0045), plugin packages (ADR 0047).
        await minioClient.MakeBucketAsync(new MakeBucketArgs().WithBucket("dcms-sites"));
        await minioClient.MakeBucketAsync(new MakeBucketArgs().WithBucket("dcms-solutions"));
        await minioClient.MakeBucketAsync(new MakeBucketArgs().WithBucket("dcms-plugins"));

        await using (var nats = new NatsClient(_nats.GetConnectionString()))
        {
            var js = nats.CreateJetStreamContext();
            await js.CreateStreamAsync(new StreamConfig("TENANCY", ["tenant.>", "plugin.instance.>", "membership.>", "edge.>", "platform.>"]));
            await js.CreateStreamAsync(new StreamConfig("CMS", ["content.>"]));
            // The chain writer fans every appended record out to this after it commits. Not
            // needed for the record itself — that path is a row in the same transaction — but
            // without the stream the fan-out logs an error on every test that changes anything.
            await js.CreateStreamAsync(new StreamConfig("AUDIT", ["audit.>"]));
            // Media ingest publishes a processing request; without the stream every mirrored
            // image logs a publish failure.
            await js.CreateStreamAsync(new StreamConfig("MEDIA", ["media.process.>"]));
            // admin-api hosts the plugin workers; without their streams the job consumer loops
            // on "stream not found" for the life of the fixture.
            await js.CreateStreamAsync(new StreamConfig("PLUGIN_EVENTS", ["plugins.events.>"]));
            await js.CreateStreamAsync(new StreamConfig("PLUGIN_JOBS", ["plugins.jobs.>"]) { Retention = StreamConfigRetention.Workqueue });
            // The job ledger's run requests and hints (ADR 0024); admin-api hosts their housekeeping.
            await js.CreateStreamAsync(new StreamConfig("JOBS", ["jobs.run.>"]) { Retention = StreamConfigRetention.Workqueue });
            await js.CreateStreamAsync(new StreamConfig("JOBS_EVENTS", ["jobs.changed", "jobs.state"]));
        }

        MetaStub = await MetaStubServer.StartAsync();
        DriveStub = await Dcms.IntegrationTests.Media.DriveStubServer.StartAsync();
        YouTubeStub = await Dcms.IntegrationTests.Plugins.YouTubeStubServer.StartAsync();

        if (RlsEnforced)
        {
            // Migrations and RlsConfigurator are DDL, which the enforcing role cannot run. So
            // boot once as the owner to build the schema -- exactly what the migrate job does
            // in a deploy -- then grant dcms_app and boot the app under test as that role.
            await using (var migrate = Create(_postgres.GetConnectionString(), migrate: true, enforce: false, minioEndpoint))
            {
                using var _ = migrate.CreateClient();
            }
            await AppRole.GrantAsync(_postgres.GetConnectionString());
            Factory = Create(AppRole.ConnectionString(_postgres.GetConnectionString()), migrate: false, enforce: true, minioEndpoint);
            Worker = CreateWorker(AppRole.ConnectionString(_postgres.GetConnectionString()), enforce: true, minioEndpoint);
        }
        else
        {
            Factory = Create(_postgres.GetConnectionString(), migrate: true, enforce: false, minioEndpoint);
            Worker = CreateWorker(_postgres.GetConnectionString(), enforce: false, minioEndpoint);
        }

        using var client = Factory.CreateClient();
        // After admin-api, which migrates in the non-enforcing mode; the worker never does.
        using var workerClient = Worker.CreateClient();
    }

    /// <summary>
    /// ADR 0015. By default this collection runs the way admin-api runs in a deploy since phase 4:
    /// connected as <c>dcms_app</c>, <c>NOBYPASSRLS</c>, with the tenant GUC interceptor on. Every
    /// test then proves its path works under the database's isolation, not only EF's.
    ///
    /// <para>Set <c>DCMS_TEST_RLS_ENFORCE=0</c> for the owner connection instead, which is what the
    /// dev compose file still runs, because admin-api migrates at startup there.</para>
    /// </summary>
    public static bool RlsEnforced => Environment.GetEnvironmentVariable("DCMS_TEST_RLS_ENFORCE") != "0";

    private WebApplicationFactory<AdminApiApp::Program> Create(string postgres, bool migrate, bool enforce, string minioEndpoint)
        => new WebApplicationFactory<AdminApiApp::Program>().WithWebHostBuilder(builder =>
            Configure(builder, postgres, migrate, enforce, minioEndpoint));

    private WebApplicationFactory<JobsWorkerApp::Program> CreateWorker(string postgres, bool enforce, string minioEndpoint)
        => new WebApplicationFactory<JobsWorkerApp::Program>().WithWebHostBuilder(builder =>
            Configure(builder, postgres, migrate: false, enforce, minioEndpoint));

    /// <summary>One configuration for both services, as compose gives them one environment.</summary>
    internal void Configure(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder, string postgres, bool migrate, bool enforce, string minioEndpoint)
        {
            builder.UseSetting("Rls:Enforce", enforce ? "true" : "false");
            // The ledger tests claim jobs themselves; a lane consumer here would race them.
            // JobConsumerHostTests turns it back on for the host that proves the worker.
            builder.UseSetting("Jobs:Lanes:tenant:Enabled", "false");
            builder.UseSetting("Jobs:Lanes:copy:Enabled", "false");
            builder.UseSetting("Jobs:Lanes:platform:Enabled", "false");
            if (FileErrorSink.PathFromEnvironment is { } logPath)
            {
                builder.ConfigureTestServices(services =>
                    services.AddSingleton<Serilog.Core.ILogEventSink>(new FileErrorSink(logPath)));
            }
            // A Meta app has to look configured or the connect endpoint returns 501. The
            // secrets are nonsense on purpose: every call goes to the stub.
            builder.UseSetting("Social:Meta:AppId", "test-fb-app");
            builder.UseSetting("Social:Meta:AppSecret", "test-fb-secret");
            builder.UseSetting("Social:Instagram:AppId", "test-ig-app");
            builder.UseSetting("Social:Instagram:AppSecret", "test-ig-secret");
            builder.UseSetting("Social:RedirectUri", "https://admin.test/api/admin/social/callback");
            builder.UseSetting("Social:OverrideBaseUrl", MetaStub.BaseUrl);
            // The stub serves its CDN over plain http on loopback; imports reach public https only otherwise.
            builder.UseSetting("Media:ImportAllowLocal", "true");
            // Drive import looks configured; every call goes to the stub.
            builder.UseSetting("GoogleDrive:ClientId", "test-client");
            builder.UseSetting("GoogleDrive:ApiKey", "test-key");
            builder.UseSetting("GoogleDrive:AppId", "test-app");
            builder.UseSetting("GoogleDrive:ApiBase", DriveStub.ApiBase);
            // YouTube looks configured; every call goes to the stub, and only the Sync-now route
            // runs a sync (the scheduled pass would race the tests).
            builder.UseSetting("YouTube:ApiKey", "test-youtube-key");
            builder.UseSetting("YouTube:OverrideBaseUrl", YouTubeStub.BaseUrl);
            builder.UseSetting("YouTube:SyncEnabled", "false");
            // The Guestbook sample as an installed plugin: the coverage tests hold its routes to
            // the same rules as the platform's.
            builder.UseSetting("Plugins:Directory", Dcms.IntegrationTests.Cms.ContentFlowFixture.InstalledPluginsDirectory);
            // The background sync is driven explicitly by tests through the sync-now endpoint,
            // so a timer firing underneath them would only add nondeterminism.
            builder.UseSetting("Social:SyncEnabled", "false");

            builder.UseSetting("Storage:Endpoint", minioEndpoint);
            builder.UseSetting("Storage:AccessKey", _minio.GetAccessKey());
            builder.UseSetting("Storage:SecretKey", _minio.GetSecretKey());
            builder.UseSetting("Storage:UseSsl", "false");
            builder.UseSetting("Storage:MediaBucket", MediaBucket);
            builder.UseSetting("ConnectionStrings:Postgres", postgres);
            builder.UseSetting("ConnectionStrings:Redis", _redis.GetConnectionString());
            builder.UseSetting("Nats:Url", _nats.GetConnectionString());
            builder.UseSetting("Tenancy:Migrate", migrate ? "true" : "false");
            builder.UseSetting("Domains:AutoVerify", "true");
            builder.UseSetting("Scheduler:PollSeconds", "1"); // fast scheduler for tests

            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication(TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                // No Vault in tests. Reversible and clearly-marked, so an assertion that a
                // token never reaches an API response still means something.
                services.AddSingleton<Dcms.Shared.Vault.ITransitEncryptor, FakeTransitEncryptor>();
            });
        }

    public async ValueTask DisposeAsync()
    {
        if (Worker is not null)
        {
            await Worker.DisposeAsync();
        }
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }
        if (MetaStub is not null)
        {
            await MetaStub.DisposeAsync();
        }
        if (DriveStub is not null)
        {
            await DriveStub.DisposeAsync();
        }
        if (YouTubeStub is not null)
        {
            await YouTubeStub.DisposeAsync();
        }
        await Task.WhenAll(
            _postgres.DisposeAsync().AsTask(),
            _redis.DisposeAsync().AsTask(),
            _nats.DisposeAsync().AsTask(),
            _minio.DisposeAsync().AsTask());
    }
}

[CollectionDefinition(Name)]
public sealed class AdminApiCollection : ICollectionFixture<AdminApiFixture>
{
    public const string Name = "admin-api";
}
