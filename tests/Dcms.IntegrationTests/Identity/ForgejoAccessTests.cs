extern alias IdentityApp;
using IdentityApp::Dcms.Identity.Forgejo;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dcms.IntegrationTests.Identity;

/// <summary>
/// The fields identity sets on a mirrored git account (administrator, sign-in blocked) against a real
/// Forgejo: a misspelt field is ignored by Forgejo and would leave a locked account able to use git.
/// </summary>
public sealed class ForgejoAccessTests
{
    [DockerFact]
    public async Task A_locked_account_is_blocked_and_demoted_and_comes_back_on_unlock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var forgejo = await TestForgejo.StartAsync();
        await forgejo.CreateUserAsync("ada", "ada@dcms.test");
        var http = new HttpClient { BaseAddress = new Uri(forgejo.BaseUrl) };
        http.DefaultRequestHeaders.Add("Authorization", $"token {forgejo.Token}");
        var client = new ForgejoAdminClient(http, NullLogger<ForgejoAdminClient>.Instance);
        async Task<ForgejoAdminClient.ForgejoAccount> Ada() => (await client.ListAccountsAsync(ct)).Single(a => a.Login == "ada");

        (await Ada()).Should().Match<ForgejoAdminClient.ForgejoAccount>(a => !a.IsAdmin && !a.ProhibitLogin);

        await client.SetAccessAsync("ada", admin: true, prohibitLogin: null, ct);
        (await Ada()).Should().Match<ForgejoAdminClient.ForgejoAccount>(a => a.IsAdmin && !a.ProhibitLogin, "SuperAdmin administers git");

        await client.SetAccessAsync("ada", admin: false, prohibitLogin: true, ct);
        (await Ada()).Should().Match<ForgejoAdminClient.ForgejoAccount>(a => !a.IsAdmin && a.ProhibitLogin, "locked: no rights, no sign-in");
        using (var basic = new HttpClient { BaseAddress = new Uri(forgejo.BaseUrl) })
        {
            basic.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String("ada:User-passw0rd-1"u8.ToArray()));
            (await basic.GetAsync("/api/v1/user", ct)).IsSuccessStatusCode.Should().BeFalse("a blocked account cannot sign in to git");
        }

        await client.SetAccessAsync("ada", admin: null, prohibitLogin: false, ct);
        (await Ada()).ProhibitLogin.Should().BeFalse("unlocked");
        (await client.ListAccountsAsync(ct)).Single(a => a.Login == "bot").IsAdmin.Should().BeTrue("the platform's own account is untouched");
    }
}
