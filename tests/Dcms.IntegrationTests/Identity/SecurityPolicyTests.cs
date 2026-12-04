extern alias IdentityApp;

using System.Text.RegularExpressions;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Messaging.Platform;
using IdentityApp::Dcms.Identity.Domain;
using IdentityApp::Dcms.Identity.Signup;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Dcms.IntegrationTests.Identity;

/// <summary>The platform's security policy for its own accounts (ADR 0043), without a database.</summary>
public sealed class SecurityPolicyRulesTests
{
    private static PlatformSettingsSnapshot With(params (string Key, string Value)[] rows)
    {
        var snapshot = new PlatformSettingsSnapshot();
        snapshot.Replace(rows);
        return snapshot;
    }

    [Fact]
    public void Lockout_rules_go_on_a_copy_and_never_on_the_shared_options()
    {
        var shared = new IdentityOptions();
        var before = (shared.Lockout.MaxFailedAccessAttempts, shared.Lockout.DefaultLockoutTimeSpan);

        var copy = DcmsUserManager.WithLockout(shared, With((PlatformSettings.LockoutAttempts, "2"), (PlatformSettings.LockoutMinutes, "30")));

        copy.Lockout.MaxFailedAccessAttempts.Should().Be(2);
        copy.Lockout.DefaultLockoutTimeSpan.Should().Be(TimeSpan.FromMinutes(30));
        copy.Password.Should().BeSameAs(shared.Password);
        (shared.Lockout.MaxFailedAccessAttempts, shared.Lockout.DefaultLockoutTimeSpan).Should().Be(before);
    }

    [Fact]
    public async Task A_password_shorter_than_the_platform_minimum_is_refused()
    {
        var validator = new PlatformPasswordValidator(With((PlatformSettings.PasswordMinLength, "16")));
        (await validator.ValidateAsync(null!, new DcmsUser(), "fifteen-chars-x")).Succeeded.Should().BeFalse();
        (await validator.ValidateAsync(null!, new DcmsUser(), "sixteen-chars-xx")).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_sign_in_ends_after_the_session_length_however_active()
    {
        var settings = With((PlatformSettings.SessionDays, "2"));
        var now = DateTimeOffset.UtcNow;
        SessionPolicy.Expired(now.AddDays(-1), now, settings).Should().BeFalse();
        SessionPolicy.Expired(now.AddDays(-3), now, settings).Should().BeTrue();
    }
}

/// <summary>The lockout setting on a real sign-in.</summary>
[Collection(IdentityCollection.Name)]
public sealed class SecurityPolicyTests(IdentityAppFixture fixture)
{
    [DockerFact]
    public async Task An_account_locks_after_the_platform_number_of_wrong_passwords()
    {
        var ct = TestContext.Current.CancellationToken;
        var email = $"lock-{Guid.NewGuid():N}@example.test";
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
            (await users.CreateAsync(new DcmsUser { UserName = email, Email = email }, "Correct-Horse-Battery-9")).Succeeded.Should().BeTrue();
        }
        await SqlAsync("""INSERT INTO platform.settings ("Key", "Value", "UpdatedAt") VALUES ('auth.lockoutAttempts', '2', now()) ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value" """, ct);
        await fixture.Factory.Services.GetRequiredService<PlatformSettingsRefresher>().ReloadAsync(ct);
        try
        {
            var browser = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            for (var i = 0; i < 2; i++) await LoginAsync(browser, email, "wrong-password-123", ct);

            using var scope = fixture.Factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DcmsUser>>();
            (await users.IsLockedOutAsync((await users.FindByEmailAsync(email))!)).Should().BeTrue("two wrong passwords is the platform's limit here, not the default five");
        }
        finally
        {
            await SqlAsync("""DELETE FROM platform.settings WHERE "Key" = 'auth.lockoutAttempts'""", ct);
            await fixture.Factory.Services.GetRequiredService<PlatformSettingsRefresher>().ReloadAsync(ct);
        }
    }

    private static async Task LoginAsync(HttpClient browser, string email, string password, CancellationToken ct)
    {
        var page = await browser.GetStringAsync("/account/login?add=true", ct);
        var token = Regex.Match(page, """name="__RequestVerificationToken" value="([^"]+)""").Groups[1].Value;
        using var _ = await browser.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = email, ["password"] = password, ["__RequestVerificationToken"] = token,
        }), ct);
    }

    private async Task SqlAsync(string sql, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(fixture.OwnerConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
