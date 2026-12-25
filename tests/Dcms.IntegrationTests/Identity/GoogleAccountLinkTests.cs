extern alias IdentityApp;

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using IdentityApp::Dcms.Identity.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Dcms.IntegrationTests.Identity;

/// <summary>
/// Google sign-in for an email that already has an account asks whether to connect Google to
/// it — but only when Google verified that email, since the match is the only proof of
/// ownership.
///
/// <para>Google itself is not under test: a test-only route deposits the external cookie
/// exactly where the Google handler would, and the flow starts at the callback.</para>
/// </summary>
public sealed class GoogleAccountLinkTests : IAsyncLifetime
{
    private const string Email = "ada@example.test";
    private const string Password = "Correct-Horse-Battery-9";
    private const string GoogleKey = "google-sub-1234";

    private readonly PostgreSqlContainer _postgres = TestPostgres.Build();
    private readonly string _keyRing = Path.Combine(Path.GetTempPath(), $"dcms-google-link-{Guid.NewGuid():N}");
    private WebApplicationFactory<IdentityApp::Program> _factory = null!;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = new WebApplicationFactory<IdentityApp::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("Identity:Issuer", IdentityAppFixture.Issuer);
            builder.UseSetting("Identity:AllowInsecureHttp", "true");
            builder.UseSetting("Identity:Migrate", "true");
            builder.UseSetting("Identity:Seed", "true");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Nats:Url"] = "nats://localhost:4222" }));
            builder.ConfigureTestServices(services =>
            {
                services.AddDataProtection().PersistKeysToFileSystem(Directory.CreateDirectory(_keyRing));
                services.AddSingleton<IStartupFilter, FakeGoogleReturn>();
            });
        });
        using var _ = _factory.CreateClient();

        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
        var created = await users.CreateAsync(
            new DcmsUser { UserName = Email, Email = Email, DisplayName = "Ada" }, Password);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(e => e.Description)));
    }

    [DockerFact]
    public async Task Existing_email_is_asked_to_connect_and_linked_on_yes()
    {
        var ct = TestContext.Current.CancellationToken;
        var browser = await GoogleReturnedAsync(verified: true, ct);

        using var prompt = await browser.GetAsync("/account/external/callback?returnUrl=/sites", ct);
        var page = await prompt.Content.ReadAsStringAsync(ct);
        page.Should().Contain("Connect Google?", "an existing account must not be sent to the create-account form");
        (await GoogleLoginsAsync()).Should().BeEmpty("asking is not linking");

        // The account's email was never confirmed, so a stranger may have made it, with a password
        // of theirs: connecting it takes that password.
        foreach (var wrong in new[] { null, "not-the-password-1A" })
        {
            using var refused = await LinkAsync(browser, page, ct, wrong);
            (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("not this account");
            (await GoogleLoginsAsync()).Should().BeEmpty();
        }

        using var yes = await LinkAsync(browser, page, ct, Password);
        yes.StatusCode.Should().Be(HttpStatusCode.Found);
        yes.Headers.Location!.OriginalString.Should().Be("/sites");
        (await GoogleLoginsAsync()).Should().ContainSingle(l => l.ProviderKey == GoogleKey);

        // And from now on Google signs straight in.
        var later = await GoogleReturnedAsync(verified: true, ct);
        using var signIn = await later.GetAsync("/account/external/callback?returnUrl=/sites", ct);
        signIn.StatusCode.Should().Be(HttpStatusCode.Found);
        signIn.Headers.Location!.OriginalString.Should().Be("/sites");
    }

    /// <summary>Wrong passwords count towards the lock here too, and a locked account is not signed in by connecting Google.</summary>
    [DockerFact]
    public async Task Connecting_google_counts_wrong_passwords_and_respects_the_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        var browser = await GoogleReturnedAsync(verified: true, ct);
        using var prompt = await browser.GetAsync("/account/external/callback?returnUrl=/sites", ct);
        var page = await prompt.Content.ReadAsStringAsync(ct);
        for (var i = 0; i < 5; i++)
        {
            using var wrong = await LinkAsync(browser, page, ct, "not-the-password-1A");
        }

        using var locked = await LinkAsync(browser, page, ct, Password);

        locked.Headers.Location!.OriginalString.Should().StartWith("/account/login?error=1");
        (await GoogleLoginsAsync()).Should().BeEmpty("locked, even with the right password");
    }

    /// <summary>A Google account's username is its own choice, so signing in goes by the email — and it cannot be an email.</summary>
    [DockerFact]
    public async Task An_account_made_with_google_signs_in_with_its_email_and_password()
    {
        var ct = TestContext.Current.CancellationToken;
        const string email = "grace@example.test";
        var browser = await GoogleReturnedAsync(verified: true, ct, email);
        async Task<HttpResponseMessage> CompleteAsync(string username)
        {
            using var form = await browser.GetAsync("/account/external/callback?returnUrl=/sites", ct);
            return await browser.PostAsync("/account/external/complete", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = username,
                ["returnUrl"] = "/sites",
                ["__RequestVerificationToken"] = Antiforgery(await form.Content.ReadAsStringAsync(ct)),
            }), ct);
        }

        using var squat = await CompleteAsync("someone-else@example.test");
        (await squat.Content.ReadAsStringAsync(ct)).Should().Contain("cannot contain @");
        using var made = await CompleteAsync("grace");
        made.StatusCode.Should().Be(HttpStatusCode.Found);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
            (await users.AddPasswordAsync((await users.FindByEmailAsync(email))!, Password)).Succeeded.Should().BeTrue();
        }

        var fresh = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        using var login = await fresh.GetAsync("/account/login", ct);
        using var signedIn = await fresh.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = email,
            ["password"] = Password,
            ["returnUrl"] = "/sites",
            ["__RequestVerificationToken"] = Antiforgery(await login.Content.ReadAsStringAsync(ct)),
        }), ct);
        signedIn.Headers.Location!.OriginalString.Should().Be("/sites");
    }

    [DockerFact]
    public async Task Unverified_google_email_is_never_linked()
    {
        var ct = TestContext.Current.CancellationToken;
        var browser = await GoogleReturnedAsync(verified: false, ct);

        using var callback = await browser.GetAsync("/account/external/callback?returnUrl=/sites", ct);
        callback.StatusCode.Should().Be(HttpStatusCode.Found);
        callback.Headers.Location!.OriginalString.Should().StartWith("/account/login?error=external");

        // Posting the form directly is refused the same way, not just hidden.
        using var login = await browser.GetAsync("/account/login", ct);
        using var forced = await LinkAsync(browser, await login.Content.ReadAsStringAsync(ct), ct);
        forced.Headers.Location!.OriginalString.Should().StartWith("/account/login?error=external");
        (await GoogleLoginsAsync()).Should().BeEmpty();
    }

    [DockerFact]
    public async Task Unverified_google_email_never_creates_an_account()
    {
        var ct = TestContext.Current.CancellationToken;
        const string stranger = "nobody-yet@example.test";
        var browser = await GoogleReturnedAsync(verified: false, ct, stranger);

        using var callback = await browser.GetAsync("/account/external/callback?returnUrl=/sites", ct);
        callback.Headers.Location!.OriginalString.Should().StartWith("/account/login?error=external");

        // Posting the create form directly is refused the same way.
        using var login = await browser.GetAsync("/account/login", ct);
        var token = Regex.Match(await login.Content.ReadAsStringAsync(ct), """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        using var forced = await browser.PostAsync("/account/external/complete", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "squatter",
            ["returnUrl"] = "/sites",
            ["__RequestVerificationToken"] = token,
        }), ct);
        forced.Headers.Location!.OriginalString.Should().StartWith("/account/login?error=external");

        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
        (await users.FindByEmailAsync(stranger)).Should().BeNull("an address Google never proved must not become a confirmed account");
    }

    private async Task<HttpClient> GoogleReturnedAsync(bool verified, CancellationToken ct, string email = Email)
    {
        var browser = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        (await browser.GetAsync($"/test/google-returned?verified={verified}&email={Uri.EscapeDataString(email)}", ct)).EnsureSuccessStatusCode();
        return browser;
    }

    private static Task<HttpResponseMessage> LinkAsync(HttpClient browser, string page, CancellationToken ct, string? password = null)
    {
        return browser.PostAsync("/account/external/link", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["returnUrl"] = "/sites",
            ["password"] = password ?? "",
            ["__RequestVerificationToken"] = Antiforgery(page),
        }), ct);
    }

    private static string Antiforgery(string page) =>
        Regex.Match(page, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;

    private async Task<IList<UserLoginInfo>> GoogleLoginsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
        return await users.GetLoginsAsync((await users.FindByEmailAsync(Email))!);
    }

    // What the Google handler leaves behind after a successful challenge: the external cookie
    // holding the provider's subject and email, tagged with the provider name.
    private sealed class FakeGoogleReturn : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // Not app.Map: that moves the prefix into PathBase and the cookie gets scoped to it.
            app.Use(async (http, nextMiddleware) =>
            {
                if (http.Request.Path != "/test/google-returned")
                {
                    await nextMiddleware();
                    return;
                }
                var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, GoogleKey),
                        new Claim(ClaimTypes.Email, http.Request.Query["email"].FirstOrDefault() ?? Email),
                        // As the JSON claim action maps Google's boolean.
                        new Claim("email_verified", http.Request.Query["verified"] == "True" ? "True" : "False"),
                    ], "Google"));
                var props = new AuthenticationProperties();
                props.Items["LoginProvider"] = "Google";
                await http.SignInAsync(IdentityConstants.ExternalScheme, principal, props);
            });
            next(app);
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
        await _postgres.DisposeAsync();
        if (Directory.Exists(_keyRing))
        {
            Directory.Delete(_keyRing, recursive: true);
        }
    }
}
