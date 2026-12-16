extern alias JobsWorkerApp;
extern alias AdminApiApp;
using Minio;
using Minio.DataModel.Args;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Dcms.IntegrationTests.Social;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Security;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Testcontainers.Nats;

namespace Dcms.IntegrationTests.Cms;

/// <summary>
/// Boots admin-api (authoring) AND content-api (delivery) against shared
/// Postgres + Redis + NATS containers, exercising the full publish → outbox →
/// delivery vertical. admin-api applies migrations; content-api reads.
/// </summary>
public sealed class ContentFlowFixture : IAsyncLifetime
{
    /// <summary>Where the test build installs plugins for the hosts to load (Plugins:Directory).</summary>
    public static readonly string InstalledPluginsDirectory = Path.Combine(AppContext.BaseDirectory, "installed-plugins");

    private readonly PostgreSqlContainer _postgres = TestPostgres.Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7").Build();
    private readonly NatsContainer _nats = new NatsBuilder("nats:2.11").WithCommand("--jetstream").Build();

    // Plugins' blobs (dcms.blobs) live in the media bucket: Dynamic Apps stores a bulk job's
    // request there before queuing it (ADR 0024).
    private readonly Testcontainers.Minio.MinioContainer _minio = TestMinio.Build();
    private const string MediaBucket = "dcms-media-test";

    public WebApplicationFactory<AdminApiApp::Program> Admin { get; private set; } = null!;
    public WebApplicationFactory<JobsWorkerApp::Program> Worker { get; private set; } = null!;
    public WebApplicationFactory<Program> Content { get; private set; } = null!;

    /// <summary>In-process stand-in for the Meta Graph API. Inert unless a test drives it.</summary>
    public MetaStubServer MetaStub { get; private set; } = null!;

    /// <summary>
    /// The scope content-api presents to admin-api. Mutable so a test can prove the guard
    /// actually refuses the wrong one — a scope check nothing has ever failed is decoration.
    /// </summary>
    public string ServiceScope { get; set; } = "dcms.social";

    /// <summary>The fixture's NATS server, for tests that read a stream directly.</summary>
    public string NatsUrl => _nats.GetConnectionString();

    /// <summary>Raw Postgres connection string, as the owner — for seeding rows a test needs directly.</summary>
    public string PostgresConnectionString => _postgres.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), _nats.StartAsync(), _minio.StartAsync());
        await new MinioClient()
            .WithEndpoint($"{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}")
            .WithCredentials(_minio.GetAccessKey(), _minio.GetSecretKey())
            .Build()
            .MakeBucketAsync(new MakeBucketArgs().WithBucket(MediaBucket));
        await new MinioClient()
            .WithEndpoint($"{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}")
            .WithCredentials(_minio.GetAccessKey(), _minio.GetSecretKey())
            .Build()
            .MakeBucketAsync(new MakeBucketArgs().WithBucket("dcms-plugins"));

        await using (var nats = new NatsClient(_nats.GetConnectionString()))
        {
            var js = nats.CreateJetStreamContext();
            await js.CreateStreamAsync(new StreamConfig("TENANCY", ["tenant.>", "plugin.instance.>", "membership.>", "edge.>", "platform.>"]));
            await js.CreateStreamAsync(new StreamConfig("CMS", ["content.>"]));
            await js.CreateStreamAsync(new StreamConfig("ANALYTICS", ["analytics.>"]));
            await js.CreateStreamAsync(new StreamConfig("NOTIFY", ["notify.>"]));
            // Plugin events (visitor.registered, form.submitted) and the admin-api job consumer.
            await js.CreateStreamAsync(new StreamConfig("PLUGIN_EVENTS", ["plugins.events.>"]));
            await js.CreateStreamAsync(new StreamConfig("PLUGIN_JOBS", ["plugins.jobs.>"]) { Retention = StreamConfigRetention.Workqueue });
            // The job ledger's run requests and hints (ADR 0024); admin-api hosts their housekeeping.
            await js.CreateStreamAsync(new StreamConfig("JOBS", ["jobs.run.>"]) { Retention = StreamConfigRetention.Workqueue });
            await js.CreateStreamAsync(new StreamConfig("JOBS_EVENTS", ["jobs.changed", "jobs.state"]));
            // Mail is only queued here (no email-worker runs); without the stream every send fails.
            await js.CreateStreamAsync(new StreamConfig("EMAIL", ["email.>"]) { Retention = StreamConfigRetention.Workqueue });
        }

        MetaStub = await MetaStubServer.StartAsync();

        // admin-api and jobs-worker take the same settings, as compose gives them (ADR 0036).
        void AdminPlane(IWebHostBuilder b)
        {
            ApplySettings(b);
            b.UseSetting("Tenancy:Migrate", "true");
            // Enough of a Meta app to get past the "not configured" 501; every call goes to
            // the stub. The sync timer stays off — these tests are about the live path.
            b.UseSetting("Social:Meta:AppId", "test-fb-app");
            b.UseSetting("Social:Meta:AppSecret", "test-fb-secret");
            b.UseSetting("Social:RedirectUri", "https://admin.test/api/admin/social/callback");
            b.UseSetting("Social:OverrideBaseUrl", MetaStub.BaseUrl);
            b.UseSetting("Media:ImportAllowLocal", "true");
            b.UseSetting("Social:SyncEnabled", "false");
            // External API connections (ApiConnectionTests): the stub provider is plain http on
            // loopback, and the background refresher stays out of the way of the tests' timing.
            b.UseSetting("Connections:AllowLocal", "true");
            b.UseSetting("Connections:PollSeconds", "3600");
            b.ConfigureTestServices(services =>
            {
                services.AddAuthentication(TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.AddSingleton<Dcms.Shared.Vault.ITransitEncryptor, FakeTransitEncryptor>();
                // No identity here: the realm admin API is an in-memory fake (UserAuth tests).
                services.AddSingleton(new Dcms.Shared.Security.Realms.RealmAdminClient(
                    new HttpClient(Realms) { BaseAddress = new Uri("http://identity.test/") }, new StubServiceTokenProvider()));
                // The site preview proxy's way to content-api: the in-memory one, started below.
                services.AddHttpClient("content-api")
                    .ConfigurePrimaryHttpMessageHandler(() => new ContentServerHandler(this))
                    .ConfigureHttpClient(client => client.BaseAddress = new Uri("http://content.test/"));
            });
        }
        Admin = new WebApplicationFactory<AdminApiApp::Program>().WithWebHostBuilder(AdminPlane);

        // Force admin host start (migrations) before content reads.
        using (Admin.CreateClient()) { }
        // The outboxes, event consumers and plugin workers the flows rely on.
        Worker = new WebApplicationFactory<JobsWorkerApp::Program>().WithWebHostBuilder(AdminPlane);
        using (Worker.CreateClient()) { }

        // ADR 0015 phase 4: content-api runs as it does in a deploy, on dcms_app (NOBYPASSRLS)
        // with the tenant GUC interceptor on. admin-api above stays the owner, as the migrate
        // job is.
        await AppRole.GrantAsync(_postgres.GetConnectionString());

        Content = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            ApplySettings(b);
            b.UseSetting("ConnectionStrings:Postgres", AppRole.ConnectionString(_postgres.GetConnectionString()));
            b.UseSetting("Rls:Enforce", "true");
            b.ConfigureTestServices(services =>
            {
                if (FileErrorSink.PathFromEnvironment is { } logPath)
                {
                    services.AddSingleton<Serilog.Core.ILogEventSink>(new FileErrorSink(logPath));
                }

                // There is no identity server in this fixture, and minting real OIDC tokens
                // would test OpenIddict rather than the stories path.
                services.AddSingleton<IServiceTokenProvider>(new StubServiceTokenProvider());

                // Realm tokens (DcmsUser, ADR 0022) signed by a test key instead of identity's.
                services.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
                    Dcms.Plugins.UserAuth.UserAuthentication.SchemeName, UserAuth.RealmTokens.Trust);
                // users.people@1 asks identity's realm directory with the user's token: the same fake.
                services.AddSingleton(new Dcms.Shared.Security.Realms.RealmDirectoryClient(
                    new HttpClient(Realms) { BaseAddress = new Uri("http://identity.test/") }));

                // Point content-api's admin-api client at the in-memory admin host, translating
                // the bearer into the test scheme's headers. The scope travels for real, so
                // ServicePrincipalGuard is genuinely in the path rather than bypassed.
                services.AddHttpClient(Dcms.Plugins.Meta.Core.StoryDeliveryEndpoints.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new ServicePrincipalHandler(this))
                    .ConfigureHttpClient(client => client.BaseAddress = new Uri("http://admin.test"));
            });
        });
        using (Content.CreateClient()) { }
    }

    private void ApplySettings(IWebHostBuilder b)
    {
        b.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
        b.UseSetting("ConnectionStrings:Redis", _redis.GetConnectionString());
        b.UseSetting("Nats:Url", _nats.GetConnectionString());
        b.UseSetting("Storage:Endpoint", $"{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}");
        b.UseSetting("Storage:AccessKey", _minio.GetAccessKey());
        b.UseSetting("Storage:SecretKey", _minio.GetSecretKey());
        b.UseSetting("Storage:UseSsl", "false");
        b.UseSetting("Storage:MediaBucket", MediaBucket);
        // The Guestbook sample, loaded as an installed plugin (see the csproj's InstallSamplePlugin).
        b.UseSetting("Plugins:Directory", InstalledPluginsDirectory);
        // Older plugin majors beside the current builds (ADR 0047): apps on the current version are unaffected.
        b.UseSetting("Plugins:SideBySide", "true");
        b.UseSetting("Plugins:VersionCache", Path.Combine(Path.GetTempPath(), "dcms-plugin-versions-" + Guid.NewGuid().ToString("N")[..8]));
    }

    /// <summary>Returns whatever it is asked for: the value is never validated in this fixture.</summary>
    /// <summary>identity's realm admin API, in memory, behind admin-api's RealmAdminClient.</summary>
    public UserAuth.FakeRealmApi Realms { get; } = new();

    private sealed class StubServiceTokenProvider : IServiceTokenProvider
    {
        public Task<string> GetTokenAsync(string scope, CancellationToken ct = default) =>
            Task.FromResult($"stub-{scope}");
    }

    /// <summary>admin-api's requests to content-api, into the content test server (created after admin-api, so resolved on first use).</summary>
    private sealed class ContentServerHandler(ContentFlowFixture fixture) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            InnerHandler ??= fixture.Content.Server.CreateHandler();
            return base.SendAsync(request, ct);
        }
    }

    /// <summary>
    /// Sends content-api's request into the admin test server as a client-credentials caller:
    /// a non-guid subject (so it is a service principal, not a user) plus the granted scope.
    /// </summary>
    private sealed class ServicePrincipalHandler(ContentFlowFixture fixture) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            InnerHandler ??= fixture.Admin.Server.CreateHandler();
            request.Headers.Remove("X-Test-Sub");
            request.Headers.Add("X-Test-Sub", "dcms-admin-api");
            request.Headers.Add("X-Test-Scope", fixture.ServiceScope);
            return base.SendAsync(request, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (MetaStub is not null) await MetaStub.DisposeAsync();
        if (Worker is not null) await Worker.DisposeAsync();
        if (Admin is not null) await Admin.DisposeAsync();
        if (Content is not null) await Content.DisposeAsync();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask(), _nats.DisposeAsync().AsTask(),
            _minio.DisposeAsync().AsTask());
    }
}

[CollectionDefinition(Name)]
public sealed class ContentFlowCollection : ICollectionFixture<ContentFlowFixture>
{
    public const string Name = "content-flow";
}
