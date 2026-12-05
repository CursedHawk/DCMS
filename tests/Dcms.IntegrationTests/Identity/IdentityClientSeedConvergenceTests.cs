extern alias IdentityApp;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using Testcontainers.PostgreSql;

namespace Dcms.IntegrationTests.Identity;

/// <summary>
/// The seeder must be able to REPAIR an OIDC client, not only create one.
///
/// <para>Both SPA clients used to be seeded create-if-absent, so a client first registered on a
/// host whose configuration was wrong stayed wrong for the life of that database. That is not
/// hypothetical: the platform console's redirect URIs were set on the <c>identity</c> service
/// but not on <c>identity-migrate</c> — the job that actually runs this seeder — so the client
/// was registered against <c>localhost</c>, and every sign-in was refused with
/// "The specified 'redirect_uri' is not valid for this client application". No redeploy could
/// fix it, because seeding skipped a client that already existed.</para>
///
/// <para>This boots the real identity service twice against one database, with different
/// redirect URIs, and asserts the second boot wins. It carries its own Postgres rather than
/// joining the shared fixture because the whole point is the second startup.</para>
/// </summary>
public sealed class IdentityClientSeedConvergenceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = TestPostgres.Build();

    public ValueTask InitializeAsync() => new(_postgres.StartAsync());

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    [DockerFact]
    public async Task Reseeding_moves_an_existing_client_onto_the_configured_redirect_uris()
    {
        var ct = TestContext.Current.CancellationToken;

        // First boot: the mis-configured host. This is exactly what vps1 had.
        await using (var wrong = Boot("http://localhost:5174/auth/callback", "http://localhost:5174/"))
        {
            (await RedirectUrisAsync(wrong, ct))
                .Should().BeEquivalentTo(["http://localhost:5174/auth/callback"]);
        }

        // Second boot: same database, corrected configuration — i.e. the next deploy.
        await using var fixedUp = Boot("https://platform.example.test/auth/callback", "https://platform.example.test/");

        (await RedirectUrisAsync(fixedUp, ct))
            .Should().BeEquivalentTo(["https://platform.example.test/auth/callback"]);
        (await PostLogoutUrisAsync(fixedUp, ct))
            .Should().BeEquivalentTo(["https://platform.example.test/"]);
    }

    [DockerFact]
    public async Task Reseeding_takes_away_a_scope_the_client_no_longer_needs()
    {
        var ct = TestContext.Current.CancellationToken;
        const string redirect = "https://platform.example.test/auth/callback";
        const string postLogout = "https://platform.example.test/";

        // First boot, then hand the client back the scope an older deploy gave it. This is the
        // state every existing database is in: dcms-platform-spa could ask for dcms.admin,
        // because the console used to call admin-api directly.
        await using (var before = Boot(redirect, postLogout))
        {
            using var scope = before.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var application = await manager.FindByClientIdAsync("dcms-platform-spa", ct);
            var descriptor = new OpenIddictApplicationDescriptor();
            await manager.PopulateAsync(descriptor, application!, ct);
            descriptor.Permissions.Add(OpenIddictConstants.Permissions.Prefixes.Scope + "dcms.admin");
            await manager.PopulateAsync(application!, descriptor, ct);
            await manager.UpdateAsync(application!, ct);
        }

        // The next deploy. Removing a scope from a shipped client was a silent no-op until the
        // seeder learned to converge them, which is the whole reason this step could ship at
        // all -- and the failure mode of getting it wrong is a console that still holds a token
        // for an API it is no longer allowed to call.
        await using var after = Boot(redirect, postLogout);
        var permissions = (await DescribeAsync(after, ct)).Permissions;

        permissions.Should().Contain(OpenIddictConstants.Permissions.Prefixes.Scope + "dcms.platform");
        permissions.Should().NotContain(OpenIddictConstants.Permissions.Prefixes.Scope + "dcms.admin");
    }

    /// <summary>
    /// ADR 0014 phase 1: the edge client gains the scope it will need to hold the admin
    /// console's API token, and it has to gain it on a database that already exists.
    ///
    /// <para><b>This is the ordering hazard the phase is built around.</b> Once the edge is
    /// told to request <c>dcms.admin</c>, OpenIddict refuses the whole authorization request
    /// until this permission is present — and that refusal takes Grafana and Forgejo sign-in
    /// with it, because they share the client. The edge client has existed on every deployed
    /// database since the YARP migration, and the seeder used to converge only its URIs and its
    /// secret, so a permission added to the descriptor would have applied to fresh installs
    /// only. The one host that matters is the one that has been running longest.</para>
    /// </summary>
    [DockerFact]
    public async Task Reseeding_grants_the_edge_client_the_scope_the_console_bff_needs()
    {
        var ct = TestContext.Current.CancellationToken;
        const string secret = "edge-test-secret";

        // First boot registers the client as it existed before this change: no dcms.admin.
        await using (var before = Boot("https://platform.example.test/auth/callback", "https://platform.example.test/", secret))
        {
            using var scope = before.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var application = await manager.FindByClientIdAsync("dcms-edge", ct);
            var descriptor = new OpenIddictApplicationDescriptor();
            await manager.PopulateAsync(descriptor, application!, ct);
            descriptor.Permissions.Remove(OpenIddictConstants.Permissions.Prefixes.Scope + "dcms.admin");
            await manager.PopulateAsync(application!, descriptor, ct);
            await manager.UpdateAsync(application!, ct);
        }

        // The next deploy.
        await using var after = Boot("https://platform.example.test/auth/callback", "https://platform.example.test/", secret);
        var permissions = (await DescribeAsync(after, ct, "dcms-edge")).Permissions;

        permissions.Should().Contain(OpenIddictConstants.Permissions.Prefixes.Scope + "dcms.admin");
        // Everything the edge already had is still there. Converging a permission set by
        // replacing it is exactly how a client loses one nobody meant to take away, and the
        // symptom would be Grafana sign-in failing on a claim that is suddenly absent.
        permissions.Should().Contain(OpenIddictConstants.Permissions.Scopes.Email);
        permissions.Should().Contain(OpenIddictConstants.Permissions.Scopes.Profile);
        permissions.Should().Contain(OpenIddictConstants.Permissions.Scopes.Roles);
        // offline_access rides on the grant type rather than a scope permission, so this is the
        // one that authorises the refresh the BFF session lives on.
        permissions.Should().Contain(OpenIddictConstants.Permissions.GrantTypes.RefreshToken);
    }

    /// <summary>
    /// F107: a service client first seeded with one secret (on vps1, possibly the published
    /// development one) must move to the configured secret on the next deploy, or rotating it in
    /// Vault would change nothing on a database that already exists.
    /// </summary>
    [DockerFact]
    public async Task Reseeding_moves_a_service_client_onto_the_configured_secret()
    {
        var ct = TestContext.Current.CancellationToken;
        const string redirect = "https://platform.example.test/auth/callback";
        const string postLogout = "https://platform.example.test/";

        await using (Boot(redirect, postLogout, consoleSecret: "console-secret-before")) { }

        await using var after = Boot(redirect, postLogout, consoleSecret: "console-secret-after");
        using var scope = after.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var client = await manager.FindByClientIdAsync("dcms-platform-api-service", ct);

        (await manager.ValidateClientSecretAsync(client!, "console-secret-after", ct)).Should().BeTrue();
        (await manager.ValidateClientSecretAsync(client!, "console-secret-before", ct)).Should().BeFalse();
    }

    private WebApplicationFactory<IdentityApp::Program> Boot(
        string redirect, string postLogout, string? edgeSecret = null, string? consoleSecret = null)
    {
        var factory = new WebApplicationFactory<IdentityApp::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("Identity:Issuer", IdentityAppFixture.Issuer);
            builder.UseSetting("Identity:AllowInsecureHttp", "true");
            builder.UseSetting("Identity:Migrate", "true");
            builder.UseSetting("Identity:Seed", "true");
            builder.UseSetting("Identity:PlatformSpa:RedirectUris", redirect);
            builder.UseSetting("Identity:PlatformSpa:PostLogoutUris", postLogout);
            if (edgeSecret is not null)
            {
                // Without a secret the edge client is not seeded at all -- deliberately, so an
                // installation with no edge auth does not carry a dead client.
                builder.UseSetting("Identity:Edge:Secret", edgeSecret);
            }
            if (consoleSecret is not null)
            {
                builder.UseSetting("Identity:PlatformApiService:Secret", consoleSecret);
            }
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Nats:Url"] = "nats://localhost:4222",
                }));
        });

        // Forces host start, which runs the seeder hosted service.
        factory.CreateClient().Dispose();
        return factory;
    }

    private static async Task<IReadOnlyList<string>> RedirectUrisAsync(
        WebApplicationFactory<IdentityApp::Program> factory, CancellationToken ct) =>
        (await DescribeAsync(factory, ct)).RedirectUris.Select(u => u.ToString()).ToList();

    private static async Task<IReadOnlyList<string>> PostLogoutUrisAsync(
        WebApplicationFactory<IdentityApp::Program> factory, CancellationToken ct) =>
        (await DescribeAsync(factory, ct)).PostLogoutRedirectUris.Select(u => u.ToString()).ToList();

    private static async Task<OpenIddictApplicationDescriptor> DescribeAsync(
        WebApplicationFactory<IdentityApp::Program> factory, CancellationToken ct,
        string clientId = "dcms-platform-spa")
    {
        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var application = await manager.FindByClientIdAsync(clientId, ct);
        application.Should().NotBeNull($"the seeder must register {clientId}");

        var descriptor = new OpenIddictApplicationDescriptor();
        await manager.PopulateAsync(descriptor, application!, ct);
        return descriptor;
    }
}
