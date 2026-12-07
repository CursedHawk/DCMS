extern alias IdentityApp;

using System.Net;
using System.Text.RegularExpressions;
using Dcms.Shared.Messaging.Platform;
using IdentityApp::Dcms.Identity.Domain;
using IdentityApp::Dcms.Identity.Signup;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dcms.IntegrationTests.Identity;

/// <summary>Who may create a platform account (ADR 0043): the gate, and the confirmation invite-only sign-up requires.</summary>
[Collection(IdentityCollection.Name)]
public sealed class SignupPolicyTests(IdentityAppFixture fixture)
{
    private const string Password = "Correct-Horse-Battery-9";

    [DockerFact]
    public async Task Invite_only_admits_an_invited_address_and_holds_it_until_confirmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var invited = $"inv-{Guid.NewGuid():N}@example.test";
        await SqlAsync("""INSERT INTO platform.settings ("Key", "Value", "UpdatedAt") VALUES ('signup.mode', '"invite"', now()) ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value" """, ct);
        await SqlAsync($"""
            INSERT INTO tenancy.invitations ("Id", "TenantId", "Email", "TokenHash", "RoleIdsCsv", "ExpiresAt", "CreatedAt")
            VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', '{invited}', 'h-{Guid.NewGuid():N}', '', now() + interval '1 day', now())
            """, ct);
        // Forgejo sync on, pointed at nothing: every mirror attempt fails inline and leaves an
        // outbox row, so the rows show whether (and when) a git account was asked for.
        await using var host = fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forgejo:AdminToken", "test-admin-token");
            b.UseSetting("Forgejo:BaseUrl", "http://127.0.0.1:9");
        });
        await ReloadAsync(ct);
        await ReloadAsync(ct, host);
        try
        {
            var browser = Browser(host);
            (await PostFormAsync(browser, "/account/register", Register($"nobody-{Guid.NewGuid():N}@example.test"), ct))
                .Should().Contain("by invitation");

            (await PostFormAsync(browser, "/account/register", Register(invited.ToUpperInvariant()), ct))
                .Should().Contain("Check your email");
            (await OutboxRowsAsync(invited, ct)).Should().Be(0, "no git account for an address nobody has proven yet (F201)");

            var login = await PostFormAsync(browser, "/account/login", new() { ["email"] = invited, ["password"] = Password }, ct, page: "/account/login?add=true");
            login.Should().Contain("error=1", "an unconfirmed account cannot sign in, and is answered exactly like a wrong password (F202)");
            (await PostFormAsync(browser, "/account/login", new() { ["email"] = invited, ["password"] = "Wrong-Horse-Battery-9" }, ct, page: "/account/login?add=true"))
                .Should().Be(login, "the right password must not be told apart from a wrong one before confirmation");

            using (var scope = host.Services.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
                var user = (await users.FindByEmailAsync(invited))!;
                user.EmailConfirmationRequired.Should().BeTrue();
                var token = await users.GenerateEmailConfirmationTokenAsync(user);
                var confirmed = await browser.GetStringAsync($"/account/confirm-email?userId={user.Id}&token={Uri.EscapeDataString(token)}", ct);
                confirmed.Should().Contain("Email confirmed");
            }

            (await PostFormAsync(browser, "/account/login", new() { ["email"] = invited, ["password"] = Password }, ct, page: "/account/login?add=true"))
                .Should().NotContain("error=");
            (await OutboxRowsAsync(invited, ct)).Should().BeGreaterThan(0, "the first sign-in after confirming asks for the git account");
        }
        finally
        {
            await SqlAsync("""DELETE FROM platform.settings WHERE "Key" = 'signup.mode'""", ct);
            await ReloadAsync(ct);
            await ReloadAsync(ct, host);
        }
    }

    private async Task<long> OutboxRowsAsync(string email, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.OwnerConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""SELECT count(*) FROM identity.forgejo_sync_outbox WHERE lower("Email") = lower(@e)""", conn);
        cmd.Parameters.AddWithValue("e", email);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    [DockerFact]
    public async Task A_closed_platform_offers_no_sign_up()
    {
        var ct = TestContext.Current.CancellationToken;
        await SqlAsync("""INSERT INTO platform.settings ("Key", "Value", "UpdatedAt") VALUES ('signup.mode', '"closed"', now()) ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value" """, ct);
        await ReloadAsync(ct);
        try
        {
            var browser = Browser();
            (await browser.GetStringAsync("/account/register", ct)).Should().Contain("Sign-up is closed");
            (await browser.GetStringAsync("/account/login?add=true", ct)).Should().NotContain("/account/register");
        }
        finally
        {
            await SqlAsync("""DELETE FROM platform.settings WHERE "Key" = 'signup.mode'""", ct);
            await ReloadAsync(ct);
        }
    }

    private static Dictionary<string, string> Register(string email) =>
        new() { ["email"] = email, ["password"] = Password, ["confirmPassword"] = Password };

    private HttpClient Browser(WebApplicationFactory<IdentityApp::Program>? host = null) => (host ?? fixture.Factory).CreateClient(
        new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private Task ReloadAsync(CancellationToken ct, WebApplicationFactory<IdentityApp::Program>? host = null) =>
        (host ?? fixture.Factory).Services.GetRequiredService<PlatformSettingsRefresher>().ReloadAsync(ct);

    /// <summary>The form's page for its antiforgery token, then the POST. Returns the page, or the redirect's location.</summary>
    private static async Task<string> PostFormAsync(HttpClient browser, string action, Dictionary<string, string> fields, CancellationToken ct, string? page = null)
    {
        var form = await browser.GetStringAsync(page ?? action, ct);
        fields["__RequestVerificationToken"] = Regex.Match(form, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        using var response = await browser.PostAsync(action, new FormUrlEncodedContent(fields), ct);
        return response.StatusCode == HttpStatusCode.Redirect || response.StatusCode == HttpStatusCode.Found
            ? response.Headers.Location!.ToString()
            : await response.Content.ReadAsStringAsync(ct);
    }

    private async Task SqlAsync(string sql, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.OwnerConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>The gate alone: no database, so it runs without Docker.</summary>
public sealed class SignupGateTests
{
    [Theory]
    [InlineData("open", "", "a@x.test", false, SignupRefusal.None)]
    [InlineData("open", "x.test", "a@X.TEST", false, SignupRefusal.None)]
    [InlineData("open", "x.test", "a@y.test", false, SignupRefusal.Domain)]
    [InlineData("open", "x.test", "a@y.test", true, SignupRefusal.None)]
    [InlineData("invite", "", "a@x.test", false, SignupRefusal.NotInvited)]
    [InlineData("invite", "", "a@x.test", true, SignupRefusal.None)]
    [InlineData("closed", "", "a@x.test", true, SignupRefusal.Closed)]
    public void The_gate_decides_by_mode_domain_and_invitation(string mode, string domains, string email, bool invited, SignupRefusal expected) =>
        SignupGate.Decide(mode, domains.Length == 0 ? [] : domains.Split(','), email, invited).Should().Be(expected);

    private static Dcms.Shared.Data.Platform.PlatformSettingsSnapshot Settings(params (string Key, string Json)[] rows)
    {
        var s = new Dcms.Shared.Data.Platform.PlatformSettingsSnapshot();
        s.Replace(rows);
        return s;
    }

    [Fact]
    public void The_notice_says_why_and_invite_mode_needs_a_confirmed_address()
    {
        var open = Settings();
        SignupGate.Notice(open).Should().BeNull();
        SignupGate.Closed(open).Should().BeFalse();
        SignupGate.Message(SignupRefusal.None, open).Should().BeEmpty();

        var closed = Settings((Dcms.Shared.Data.Platform.PlatformSettings.SignupMode, "\"closed\""));
        SignupGate.Closed(closed).Should().BeTrue();
        SignupGate.Notice(closed).Should().Contain("closed");

        var invite = Settings((Dcms.Shared.Data.Platform.PlatformSettings.SignupMode, "\"invite\""));
        SignupGate.Notice(invite).Should().Contain("invitation");
        SignupGate.ConfirmationRequired(invite).Should().BeTrue();

        var domains = Settings((Dcms.Shared.Data.Platform.PlatformSettings.SignupAllowedDomains, """["corp.test"]"""));
        SignupGate.Notice(domains).Should().Contain("corp.test");
        SignupGate.ConfirmationRequired(domains).Should().BeFalse();
    }
}
