extern alias IdentityApp;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdentityApp::Dcms.Identity.Realms;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Identity;

/// <summary>
/// Tenant realms (ADR 0022) against the real identity service: an invited enterprise user signs
/// in to their tenant's realm and the edge's client for that tenant gets tokens naming that realm
/// and only it. Accounts are strictly per tenant, a platform sign-in never satisfies a realm,
/// and disabling, lockout and group changes take effect where they must.
/// </summary>
[Collection(IdentityCollection.Name)]
public sealed class RealmTests(IdentityAppFixture fixture)
{
    private const string Password = "correct horse battery";

    [DockerFact]
    public async Task An_invited_user_signs_in_and_gets_tokens_for_their_realm_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var staff = await GroupAsync(a, "Staff", ct);
        var (userId, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct, staff);

        var browser = Browser();
        await AcceptAsync(browser, invite, ct);

        var (location, verifier) = await AuthorizeAsync(browser, a, ct);
        location.Should().StartWith($"https://{a.Host}{RealmClients.CallbackPath}", "the invitation signed the user in to the realm");
        var tokens = await ExchangeAsync(a, location, verifier, ct);

        var access = Claims(tokens.GetProperty("access_token").GetString()!);
        access.GetProperty("sub").GetString().Should().Be(userId.ToString());
        access.GetProperty("realm").GetString().Should().Be(a.TenantId.ToString());
        Values(access, "aud").Should().Equal($"dcms.realm:{a.TenantId}");
        Values(access, "groups").Should().Equal(staff.ToString());
        Claims(tokens.GetProperty("id_token").GetString()!).TryGetProperty("realm_stamp", out _)
            .Should().BeFalse("the stamp stays inside identity's own code and refresh tokens");

        // The link was single-use: setting the password restamped the account.
        using var reused = await Browser().GetAsync(invite, ct);
        (await reused.Content.ReadAsStringAsync(ct)).Should().Contain("This link does not work");
    }

    [DockerFact]
    public async Task Accounts_belong_to_one_tenant_and_a_session_reaches_no_other()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var b = await RealmAsync(ct);
        var email = $"{Guid.NewGuid():N}@corp.test";
        var (userA, invite) = await InviteAsync(a, email, ct);
        var browser = Browser();
        await AcceptAsync(browser, invite, ct);

        // Signed in to A; B's client finds no session in this browser.
        (await AuthorizeAsync(browser, b, ct)).Location.Should().StartWith($"/realm/{b.Slug}/login");

        // A's credentials mean nothing in B.
        (await PasswordSignInAsync(Browser(), b.Slug, email, Password, ct)).Should().Contain("error=1");

        // The same person can be invited to B, as a different account.
        var (userB, _) = await InviteAsync(b, email, ct);
        userB.Should().NotBe(userA);
    }

    [DockerFact]
    public async Task A_platform_sign_in_never_satisfies_a_realm()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var browser = Browser();
        using (var page = await browser.GetAsync("/account/login", ct))
        {
            var token = Antiforgery(await page.Content.ReadAsStringAsync(ct));
            using var signedIn = await browser.PostAsync("/account/login", Form(("email", "admin@dcms.local"), ("password", "Admin!23456"),
                ("__RequestVerificationToken", token)), ct);
            signedIn.StatusCode.Should().Be(HttpStatusCode.Found);
        }

        (await AuthorizeAsync(browser, a, ct)).Location.Should().StartWith($"/realm/{a.Slug}/login",
            "the SuperAdmin's platform cookie is not an account in any tenant's realm");
    }

    [DockerFact]
    public async Task Disabling_a_user_ends_their_sessions_and_refreshes()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var (userId, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct);
        var browser = Browser();
        await AcceptAsync(browser, invite, ct);
        var (location, verifier) = await AuthorizeAsync(browser, a, ct);
        var tokens = await ExchangeAsync(a, location, verifier, ct);
        (await RefreshAsync(a, tokens, ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        await AdminAsync(HttpMethod.Patch, $"/api/realms/{a.TenantId}/users/{userId}", new { status = "disabled" }, ct);

        using var refused = await RefreshAsync(a, tokens, ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(ct)).Should().Contain("invalid_grant");
        (await AuthorizeAsync(browser, a, ct)).Location.Should().StartWith($"/realm/{a.Slug}/login", "the cookie is refused too");
        (await PasswordSignInAsync(Browser(), a.Slug, (await UserAsync(a, userId, ct)).GetProperty("email").GetString()!, Password, ct))
            .Should().Contain("error=1");
    }

    [DockerFact]
    public async Task Repeated_wrong_passwords_lock_the_account()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var email = $"{Guid.NewGuid():N}@corp.test";
        var (userId, invite) = await InviteAsync(a, email, ct);
        await AcceptAsync(Browser(), invite, ct);

        for (var i = 0; i < RealmStore.MaxFailedAttempts; i++)
        {
            await PasswordSignInAsync(Browser(), a.Slug, email, "wrong password!", ct);
        }
        (await PasswordSignInAsync(Browser(), a.Slug, email, Password, ct)).Should().Contain("error=1", "locked, even with the right password");
        (await UserAsync(a, userId, ct)).GetProperty("lockedOut").GetBoolean().Should().BeTrue();
    }

    [DockerFact]
    public async Task Wrong_passwords_sent_at_once_are_all_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var email = $"{Guid.NewGuid():N}@corp.test";
        var (_, invite) = await InviteAsync(a, email, ct);
        await AcceptAsync(Browser(), invite, ct);

        var hasher = new CountingHasher();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using var scope = fixture.Factory.Services.CreateScope();
            await ActivatorUtilities.CreateInstance<RealmStore>(scope.ServiceProvider, hasher)
                .PasswordSignInAsync(a.TenantId, email, "wrong password!", ct);
        }));

        // Not the answers: a guess counted before the lock can already see it, and says "locked" too.
        hasher.Checked.Should().Be(RealmStore.MaxFailedAttempts, "the fifth locks, and the rest are not even checked");
    }

    private sealed class CountingHasher : PasswordHasher<RealmUser>
    {
        private int _checked;
        public int Checked => _checked;

        public override PasswordVerificationResult VerifyHashedPassword(RealmUser user, string hashedPassword, string providedPassword)
        {
            Interlocked.Increment(ref _checked);
            return base.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    [DockerFact]
    public async Task A_group_change_reaches_the_next_refresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var managers = await GroupAsync(a, "Managers", ct);
        var (userId, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct);
        var browser = Browser();
        await AcceptAsync(browser, invite, ct);
        var (location, verifier) = await AuthorizeAsync(browser, a, ct);
        var tokens = await ExchangeAsync(a, location, verifier, ct);
        Values(Claims(tokens.GetProperty("access_token").GetString()!), "groups").Should().BeEmpty();

        await AdminAsync(HttpMethod.Put, $"/api/realms/{a.TenantId}/groups/{managers}/members/{userId}", null, ct);
        using var refreshed = await RefreshAsync(a, tokens, ct);
        var renewed = await refreshed.Content.ReadFromJsonAsync<JsonElement>(ct);
        Values(Claims(renewed.GetProperty("access_token").GetString()!), "groups").Should().Equal(managers.ToString());
    }

    [DockerFact]
    public async Task A_sign_in_returns_only_to_an_authorization_never_off_site()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var email = $"{Guid.NewGuid():N}@corp.test";
        var (_, invite) = await InviteAsync(a, email, ct);
        await AcceptAsync(Browser(), invite, ct);

        foreach (var hostile in new[] { "/\\evil.test/", "//evil.test/", "https://evil.test/", "/account/manage" })
        {
            (await PasswordSignInAsync(Browser(), a.Slug, email, Password, ct, hostile)).Should().Be($"/realm/{a.Slug}/", hostile);
        }
        (await PasswordSignInAsync(Browser(), a.Slug, email, Password, ct, "/connect/authorize?client_id=x"))
            .Should().Be("/connect/authorize?client_id=x");
    }

    [DockerFact]
    public async Task The_realm_admin_api_answers_only_the_realms_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var client = fixture.Factory.CreateClient();

        using (var anonymous = await client.GetAsync($"/api/realms/{a.TenantId}", ct))
        {
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        // platform-api's service token: a real, valid token, without dcms.realms.
        var console = await ServiceTokenAsync("dcms-platform-api-service", "dcms-platform-api-dev-secret", "dcms.console", ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/realms/{a.TenantId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", console);
        using var forbidden = await client.SendAsync(request, ct);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // admin-api's general service client, whose secret content-api also holds, is not given
        // the scope at all: only dcms-realm-admin is.
        using var refused = await client.PostAsync("/connect/token", Form(("grant_type", "client_credentials"),
            ("client_id", "dcms-admin-api"), ("client_secret", "dcms-admin-api-dev-secret"), ("scope", "dcms.realms")), ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// A site builder's preview signs in on the console's host (#269): the realm's client accepts
    /// that one callback as well as its own site hosts — and still nobody else's.
    /// </summary>
    [DockerFact]
    public async Task A_preview_on_the_console_can_sign_in_to_the_realm()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var (_, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct);
        var browser = Browser();
        await AcceptAsync(browser, invite, ct);

        var preview = $"https://{IdentityAppFixture.PreviewHost}{RealmClients.PreviewCallbackPath}";
        var (location, verifier) = await AuthorizeAsync(browser, a, ct, preview);
        location.Should().StartWith(preview);
        var tokens = await ExchangeAsync(a, location, verifier, ct, preview);
        Claims(tokens.GetProperty("access_token").GetString()!).GetProperty("realm").GetString().Should().Be(a.TenantId.ToString());

        // Only the console's preview path: the console's own sign-in callback is not the realm's.
        using var foreign = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = a.ClientId,
            ["redirect_uri"] = $"https://{IdentityAppFixture.PreviewHost}/.edge/signin-oidc",
            ["response_type"] = "code",
            ["scope"] = "openid",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        }), ct);
        foreign.StatusCode.Should().NotBe(HttpStatusCode.Found);
    }

    /// <summary>
    /// "View as" (#269): a token for one user, minted for an administrator, that a resource server
    /// takes exactly as it takes the user's own — and that says it is a preview, and whose.
    /// </summary>
    [DockerFact]
    public async Task A_preview_token_is_the_users_own_shape_and_says_who_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var staff = await GroupAsync(a, "Staff", ct);
        var (userId, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct, staff);
        var admin = Guid.NewGuid();

        // Invited, not yet in: there is no site they could see.
        (await AdminStatusAsync(HttpMethod.Post, $"/api/realms/{a.TenantId}/users/{userId}/preview-token", new { requestedBy = admin }, ct))
            .Should().Be(HttpStatusCode.Conflict);

        var browser = Browser();
        await AcceptAsync(browser, invite, ct);
        var (location, verifier) = await AuthorizeAsync(browser, a, ct);
        var own = (await ExchangeAsync(a, location, verifier, ct)).GetProperty("access_token").GetString()!;

        var minted = await AdminAsync(HttpMethod.Post, $"/api/realms/{a.TenantId}/users/{userId}/preview-token", new { requestedBy = admin }, ct);
        var token = minted.GetProperty("accessToken").GetString()!;
        minted.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(15), TimeSpan.FromMinutes(1));

        var claims = Claims(token);
        claims.GetProperty("sub").GetString().Should().Be(userId.ToString());
        claims.GetProperty("realm").GetString().Should().Be(a.TenantId.ToString());
        claims.GetProperty("iss").GetString().Should().Be(Claims(own).GetProperty("iss").GetString());
        Values(claims, "aud").Should().Equal($"dcms.realm:{a.TenantId}");
        Values(claims, "groups").Should().Equal(staff.ToString());
        claims.GetProperty("dcms_preview").GetBoolean().Should().BeTrue();
        claims.GetProperty("act").GetProperty("sub").GetString().Should().Be(admin.ToString());

        // Signed with identity's published key, as the user's own token is.
        var keys = new Microsoft.IdentityModel.Tokens.JsonWebKeySet(await fixture.Factory.CreateClient().GetStringAsync("/.well-known/jwks", ct));
        var result = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(token,
            new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidIssuer = Claims(own).GetProperty("iss").GetString(),
                ValidAudience = $"dcms.realm:{a.TenantId}",
                IssuerSigningKeys = keys.GetSigningKeys(),
            });
        result.IsValid.Should().BeTrue(result.Exception?.Message);
    }

    /// <summary>
    /// A realm's own signed-in users can look up its people and groups to share with (#297) — by
    /// their own token, which opens only the realm that issued it, and shows only active accounts.
    /// </summary>
    [DockerFact]
    public async Task A_signed_in_user_finds_their_realms_people_and_groups_and_nobody_elses()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        var b = await RealmAsync(ct);
        var staff = await GroupAsync(a, "Staff", ct);
        await GroupAsync(b, "Other realm's group", ct);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (_, inviteMe) = await InviteAsync(a, $"me-{tag}@corp.test", ct);
        var (colleague, inviteColleague) = await InviteAsync(a, $"colleague-{tag}@corp.test", ct, staff);
        var (gone, inviteGone) = await InviteAsync(a, $"gone-{tag}@corp.test", ct);
        await InviteAsync(a, $"pending-{tag}@corp.test", ct);
        var (_, inviteStranger) = await InviteAsync(b, $"stranger-{tag}@corp.test", ct);
        await AcceptAsync(Browser(), inviteColleague, ct);
        await AcceptAsync(Browser(), inviteGone, ct);
        await AdminAsync(HttpMethod.Patch, $"/api/realms/{a.TenantId}/users/{gone}", new { status = "disabled" }, ct);

        var browser = Browser();
        await AcceptAsync(browser, inviteMe, ct);
        var (location, verifier) = await AuthorizeAsync(browser, a, ct);
        var mine = (await ExchangeAsync(a, location, verifier, ct)).GetProperty("access_token").GetString()!;

        var people = await DirectoryAsync(mine, $"/api/realm-directory/people?search={tag}", ct);
        people.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("email").GetString()).Should()
            .BeEquivalentTo([$"me-{tag}@corp.test", $"colleague-{tag}@corp.test"], "invited and disabled accounts are nobody to share with");
        var byId = await DirectoryAsync(mine, $"/api/realm-directory/people?ids={colleague},{gone}", ct);
        byId.GetProperty("items").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).Should().Equal(colleague);
        (await DirectoryAsync(mine, "/api/realm-directory/groups", ct)).EnumerateArray().Select(g => g.GetProperty("name").GetString())
            .Should().Equal("Staff");

        // Someone from another realm sees their own, never this one's.
        var stranger = Browser();
        await AcceptAsync(stranger, inviteStranger, ct);
        var (sLocation, sVerifier) = await AuthorizeAsync(stranger, b, ct);
        var theirs = (await ExchangeAsync(b, sLocation, sVerifier, ct)).GetProperty("access_token").GetString()!;
        (await DirectoryAsync(theirs, $"/api/realm-directory/people?search={tag}", ct)).GetProperty("items").EnumerateArray()
            .Select(p => p.GetProperty("email").GetString()).Should().Equal($"stranger-{tag}@corp.test");

        // Nobody, a service, and a token whose user may no longer sign in: no directory.
        var client = fixture.Factory.CreateClient();
        (await client.GetAsync("/api/realm-directory/groups", ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var service = await ServiceTokenAsync("dcms-platform-api-service", "dcms-platform-api-dev-secret", "dcms.console", ct);
        (await DirectoryStatusAsync(service, "/api/realm-directory/groups", ct)).Should().Be(HttpStatusCode.Unauthorized);
        var meId = Guid.Parse(Claims(mine).GetProperty("sub").GetString()!);
        await AdminAsync(HttpMethod.Patch, $"/api/realms/{a.TenantId}/users/{meId}", new { status = "disabled" }, ct);
        (await DirectoryStatusAsync(mine, "/api/realm-directory/groups", ct)).Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>"View as" in a preview looks up the directory as the user it shows.</summary>
    [DockerFact]
    public async Task A_preview_token_opens_the_directory_of_its_realm()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RealmAsync(ct);
        await GroupAsync(a, "Staff", ct);
        var (userId, invite) = await InviteAsync(a, $"{Guid.NewGuid():N}@corp.test", ct);
        await AcceptAsync(Browser(), invite, ct);
        var minted = await AdminAsync(HttpMethod.Post, $"/api/realms/{a.TenantId}/users/{userId}/preview-token", new { requestedBy = Guid.NewGuid() }, ct);

        (await DirectoryAsync(minted.GetProperty("accessToken").GetString()!, "/api/realm-directory/groups", ct)).EnumerateArray()
            .Select(g => g.GetProperty("name").GetString()).Should().Equal("Staff");
    }

    // ---- helpers ----

    private async Task<JsonElement> DirectoryAsync(string token, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await fixture.Factory.CreateClient().SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpStatusCode> DirectoryStatusAsync(string token, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await fixture.Factory.CreateClient().SendAsync(request, ct);
        return response.StatusCode;
    }

    private sealed record TestRealm(Guid TenantId, string Slug, string Host)
    {
        public string ClientId => RealmClients.IdFor(TenantId);
    }

    private async Task<TestRealm> RealmAsync(CancellationToken ct)
    {
        var tenantId = Guid.NewGuid();
        var slug = $"t{tenantId.ToString("N")[..12]}";
        var host = $"{slug}.sites.test";
        var info = await AdminAsync(HttpMethod.Put, $"/api/realms/{tenantId}", new { slug, name = $"Corp {slug}", hosts = new[] { host } }, ct);
        info.GetProperty("clientReady").GetBoolean().Should().BeTrue("the fixture holds the edge-sites master secret");
        return new TestRealm(tenantId, slug, host);
    }

    private async Task<Guid> GroupAsync(TestRealm realm, string name, CancellationToken ct) =>
        (await AdminAsync(HttpMethod.Post, $"/api/realms/{realm.TenantId}/groups", new { name }, ct)).GetProperty("id").GetGuid();

    private async Task<(Guid UserId, string InvitePath)> InviteAsync(TestRealm realm, string email, CancellationToken ct, params Guid[] groups)
    {
        var result = await AdminAsync(HttpMethod.Post, $"/api/realms/{realm.TenantId}/users/invite", new { email, displayName = "Pat", groups }, ct);
        var url = new Uri(result.GetProperty("inviteUrl").GetString()!);
        url.GetLeftPart(UriPartial.Authority).Should().Be(IdentityAppFixture.Issuer.TrimEnd('/'), "links point at identity's public origin");
        return (result.GetProperty("user").GetProperty("id").GetGuid(), url.PathAndQuery);
    }

    private Task<JsonElement> UserAsync(TestRealm realm, Guid userId, CancellationToken ct) =>
        AdminAsync(HttpMethod.Get, $"/api/realms/{realm.TenantId}/users/{userId}", null, ct);

    private async Task<JsonElement> AdminAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ServiceTokenAsync("dcms-realm-admin", "dcms-realm-admin-dev-secret", "dcms.realms", ct));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        using var response = await fixture.Factory.CreateClient().SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<HttpStatusCode> AdminStatusAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            await ServiceTokenAsync("dcms-realm-admin", "dcms-realm-admin-dev-secret", "dcms.realms", ct));
        request.Content = JsonContent.Create(body);
        using var response = await fixture.Factory.CreateClient().SendAsync(request, ct);
        return response.StatusCode;
    }

    private async Task<string> ServiceTokenAsync(string clientId, string secret, string scope, CancellationToken ct)
    {
        using var response = await fixture.Factory.CreateClient().PostAsync("/connect/token",
            Form(("grant_type", "client_credentials"), ("client_id", clientId), ("client_secret", secret), ("scope", scope)), ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("access_token").GetString()!;
    }

    private HttpClient Browser() => fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private static async Task AcceptAsync(HttpClient browser, string invitePath, CancellationToken ct)
    {
        using var page = await browser.GetAsync(invitePath, ct);
        var html = await page.Content.ReadAsStringAsync(ct);
        var token = Regex.Match(html, """name="token" value="([^"]+)""").Groups[1].Value;
        var slug = new Uri(new Uri("http://x"), invitePath).Segments[2].TrimEnd('/');
        using var accepted = await browser.PostAsync($"/realm/{slug}/invite", Form(
            ("token", WebUtility.HtmlDecode(token)), ("password", Password), ("confirmPassword", Password),
            ("__RequestVerificationToken", Antiforgery(html))), ct);
        accepted.StatusCode.Should().Be(HttpStatusCode.Found, await accepted.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Signs in on the realm's form; returns where it redirected (an error says so in the query).</summary>
    private static async Task<string> PasswordSignInAsync(HttpClient browser, string slug, string email, string password, CancellationToken ct,
        string returnUrl = "")
    {
        using var page = await browser.GetAsync($"/realm/{slug}/login", ct);
        var html = await page.Content.ReadAsStringAsync(ct);
        using var response = await browser.PostAsync($"/realm/{slug}/login", Form(
            ("email", email), ("password", password), ("returnUrl", returnUrl), ("__RequestVerificationToken", Antiforgery(html))), ct);
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        return response.Headers.Location!.ToString();
    }

    private static async Task<(string Location, string Verifier)> AuthorizeAsync(HttpClient browser, TestRealm realm, CancellationToken ct,
        string? redirectUri = null)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var url = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = realm.ClientId,
            ["redirect_uri"] = redirectUri ?? $"https://{realm.Host}{RealmClients.CallbackPath}",
            ["response_type"] = "code",
            ["scope"] = "openid profile email offline_access",
            ["state"] = "s",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        });
        using var response = await browser.GetAsync(url, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Found, await response.Content.ReadAsStringAsync(ct));
        return (response.Headers.Location!.ToString(), verifier);
    }

    private async Task<JsonElement> ExchangeAsync(TestRealm realm, string location, string verifier, CancellationToken ct,
        string? redirectUri = null)
    {
        using var response = await fixture.Factory.CreateClient().PostAsync("/connect/token", Form(
            ("grant_type", "authorization_code"),
            ("code", QueryHelpers.ParseQuery(new Uri(location).Query)["code"].ToString()),
            ("redirect_uri", redirectUri ?? $"https://{realm.Host}{RealmClients.CallbackPath}"),
            ("client_id", realm.ClientId),
            ("client_secret", RealmClients.SecretFor(IdentityAppFixture.EdgeSitesSecret, realm.ClientId)),
            ("code_verifier", verifier)), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private Task<HttpResponseMessage> RefreshAsync(TestRealm realm, JsonElement tokens, CancellationToken ct) =>
        fixture.Factory.CreateClient().PostAsync("/connect/token", Form(
            ("grant_type", "refresh_token"),
            ("refresh_token", tokens.GetProperty("refresh_token").GetString()!),
            ("client_id", realm.ClientId),
            ("client_secret", RealmClients.SecretFor(IdentityAppFixture.EdgeSitesSecret, realm.ClientId))), ct);

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private static string Antiforgery(string html)
    {
        var token = Regex.Match(html, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        token.Should().NotBeEmpty();
        return WebUtility.HtmlDecode(token);
    }

    private static JsonElement Claims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    /// <summary>A claim that may be one string or a list of them.</summary>
    private static List<string?> Values(JsonElement claims, string name) =>
        !claims.TryGetProperty(name, out var value) ? []
        : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString()).ToList()
        : [value.GetString()];

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
