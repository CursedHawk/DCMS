using System.Net;
using System.Security.Claims;
using System.Text;
using Dcms.Edge.Auth;
using Dcms.Edge.Protection;
using Microsoft.AspNetCore.Http;

namespace Dcms.UnitTests.Edge;

/// <summary>Guessing DCMS passwords through Forgejo's Basic authentication (F112).</summary>
public sealed class GitPasswordGuardTests : IDisposable
{
    private readonly GitPasswordGuard _guard = new(TimeProvider.System);

    [Fact]
    public async Task An_account_is_closed_to_guesses_after_its_limit_from_any_address()
    {
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            (await SendAsync("victim", $"10.0.0.{i}", answer: 401)).Status.Should().Be(401);
        }
        var next = await SendAsync("Victim", "10.0.1.1", answer: 200);
        next.Should().Be((429, false), "the right guess must not get through either");
        (await SendAsync("somebody", "10.0.1.1", answer: 200)).Should().Be((200, true));
    }

    [Fact]
    public async Task An_address_is_stopped_across_accounts()
    {
        for (var i = 0; i < GitPasswordGuard.PerAddress; i++)
        {
            (await SendAsync($"user{i}", "10.0.0.1", answer: 401)).Status.Should().Be(401);
        }
        (await SendAsync("another", "10.0.0.1", answer: 200)).Should().Be((429, false));
        (await SendAsync("another", "10.0.0.2", answer: 200)).Should().Be((200, true));
    }

    [Fact]
    public async Task The_right_password_and_other_credentials_are_never_counted()
    {
        for (var i = 0; i < GitPasswordGuard.PerAddress * 3; i++)
        {
            (await SendAsync("owner", "10.0.0.1", answer: 200)).Should().Be((200, true));
            (await SendAsync(null, "10.0.0.1", answer: 401)).Should().Be((401, true), "git asks once without a credential");
        }
    }

    [Theory]
    [InlineData("v\u0130ctim")] // Go lowers it to a plain i, .NET leaves it
    [InlineData("VICTIM")]
    [InlineData(" victim ")]
    public async Task Every_spelling_forgejo_takes_for_a_name_is_one_account(string spelling)
    {
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync("victim", $"10.1.0.{i}", answer: 401);
        }
        (await SendAsync(spelling, "10.1.1.1", answer: 200)).Should().Be((429, false));
        GitPasswordGuard.AccountOf("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("\u212Aim:x"))).Should().Be("kim");
    }

    [Theory]
    [InlineData("/api/packages/attacker/nuget/query")]
    [InlineData("/api/packages/objects/nuget/query")]
    [InlineData("//api/packages/attacker/nuget/query")]
    [InlineData("/api%2Fpackages%2Fattacker%2Fnuget/package/objects/index.json")]
    [InlineData("/attacker/site/raw/branch/main/a.txt")]
    [InlineData("/")]
    public async Task A_password_goes_no_further_where_no_git_client_sends_one(string path)
    {
        var http = Request("victim", "10.1.2.1");
        http.Request.Path = path;
        http.Request.Headers.Cookie = "session=1";
        await _guard.InvokeAsync(http, context =>
        {
            context.Request.Headers.Authorization.Should().BeEmpty();
            context.Request.Headers.Cookie.ToString().Should().Be("session=1");
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("/owner/site.git/info/refs")]
    [InlineData("/owner/site.git/git-upload-pack")]
    [InlineData("/owner/site.git/git-receive-pack")]
    [InlineData("/owner/site.git/info/lfs/objects/batch")]
    [InlineData("/owner/site/objects/info/packs")]
    [InlineData("/api/v1/repos/owner/site")]
    public async Task Git_and_api_clients_keep_their_password(string path)
    {
        var http = Request("owner", "10.1.3.1");
        http.Request.Path = path;
        await _guard.InvokeAsync(http, context =>
        {
            context.Request.Headers.Authorization.ToString().Should().StartWith("Basic ");
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("/user/login")]
    [InlineData("//user//login/")]
    [InlineData("/user/login/git-upload-pack")]
    [InlineData("/user%2flogin")]
    public async Task Forgejos_own_sign_in_form_takes_nothing_from_outside(string path)
    {
        foreach (var account in new[] { null, "victim" })
        {
            var http = Request(account, "10.1.4.1");
            http.Request.Method = "POST";
            http.Request.Path = path;
            await _guard.InvokeAsync(http, _ => throw new InvalidOperationException("forwarded"));
            http.Response.StatusCode.Should().Be(403);
        }
        (await SendAsync(null, "10.1.4.1", answer: 200, "/user/login")).Should().Be((200, true), "the page itself still opens");
    }

    [Theory]
    [InlineData("/api/v1/user", 200)]
    [InlineData("/owner/site.git/info/refs", 200)]
    [InlineData("/assets/logo.svg", 429)] // served whatever the password: proves nothing
    [InlineData("/api/healthz", 429)]
    [InlineData("/owner/site/src/branch/main/info/refs", 429)] // a page showing a file of that name
    [InlineData("/owner/site.git/objects/info/packs", 429)]
    public async Task Strangers_cannot_shut_out_an_address_that_has_signed_in(string signedInAt, int expected)
    {
        (await SendAsync("owner", "10.0.3.1", answer: 200, signedInAt)).Status.Should().Be(200);
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync("owner", $"10.0.4.{i}", answer: 401);
        }
        (await SendAsync("owner", "10.0.3.2", answer: 200)).Status.Should().Be(429);
        (await SendAsync("owner", "10.0.3.1", answer: 200)).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln")]
    [InlineData("x-oauth-basic")]
    [InlineData("")]
    public async Task Somebody_elses_token_does_not_make_an_address_the_accounts_own(string token)
    {
        // Forgejo answers 200 to anyone's token under any name.
        (await SendAsync("victim", "10.0.5.1", answer: 200, password: token)).Status.Should().Be(200);
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync("victim", $"10.0.6.{i}", answer: 401);
        }
        (await SendAsync("victim", "10.0.5.1", answer: 401)).Should().Be((429, false));
    }

    [Fact]
    public async Task A_password_travels_without_any_other_credential()
    {
        var http = Request("victim", "10.0.7.1");
        http.Request.Path = "/attacker/private.git/info/refs";
        http.Request.Headers.Cookie = "i_like_gitea=session";
        http.Request.Headers["Signature"] = "keyId=1";
        await _guard.InvokeAsync(http, context =>
        {
            context.Request.Headers.Cookie.Should().BeEmpty("Forgejo would answer as the session when the password is wrong");
            context.Request.Headers.Should().NotContainKey("Signature");
            return Task.CompletedTask;
        });

        foreach (var query in new[] { "?token=t", "?service=git-upload-pack&access_token=t" })
        {
            var mixed = Request("victim", "10.0.7.1");
            mixed.Request.QueryString = new QueryString(query);
            await _guard.InvokeAsync(mixed, _ => throw new InvalidOperationException("forwarded"));
            mixed.Response.StatusCode.Should().Be(400);
        }

        var browser = Request(null, "10.0.7.1");
        browser.Request.Headers.Cookie = "i_like_gitea=session";
        await _guard.InvokeAsync(browser, _ => Task.CompletedTask);
        browser.Request.Headers.Cookie.ToString().Should().Be("i_like_gitea=session", "nothing changes without a password");
    }

    [Fact]
    public async Task An_api_write_does_not_make_an_address_the_accounts_own()
    {
        var http = Request("victim", "10.0.8.1");
        http.Request.Method = "POST";
        await _guard.InvokeAsync(http, _ => Task.CompletedTask);
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync("victim", $"10.0.9.{i}", answer: 401);
        }
        (await SendAsync("victim", "10.0.8.1", answer: 401)).Should().Be((429, false));
    }

    [Fact]
    public async Task An_address_that_has_signed_in_still_has_a_limit_of_its_own()
    {
        await SendAsync("owner", "10.0.3.1", answer: 200);
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            (await SendAsync("owner", "10.0.3.1", answer: 401)).Status.Should().Be(401);
        }
        (await SendAsync("owner", "10.0.3.1", answer: 200)).Should().Be((429, false));
    }

    [Theory]
    [InlineData("victim")]
    [InlineData("Victim@Acme.test")]
    public async Task An_owner_shut_out_at_a_new_address_gets_back_in_by_signing_in_there(string name)
    {
        for (var i = 0; i < GitPasswordGuard.PerAccount; i++)
        {
            await SendAsync(name, $"10.0.4.{i}", answer: 401);
        }
        (await SendAsync(name, "10.0.5.1", answer: 200)).Should().Be((429, false));

        var page = Request(null, "10.0.5.1");
        page.User = new ClaimsPrincipal(new ClaimsIdentity([new("forgejo_username", "victim"), new("email", "victim@acme.test")], "edge"));
        page.Request.Path = "/";
        await _guard.InvokeAsync(page, _ => Task.CompletedTask);

        (await SendAsync(name, "10.0.5.1", answer: 200)).Should().Be((200, true));
        (await SendAsync(name, "10.0.5.2", answer: 200)).Should().Be((429, false), "nobody signed in there");
    }

    [Fact]
    public async Task Guesses_sent_at_once_are_held_to_the_limit_too()
    {
        var answers = new TaskCompletionSource();
        var forwarded = 0;
        var burst = Enumerable.Range(0, 25).Select(i =>
        {
            var http = Request("victim", $"10.0.2.{i}");
            return _guard.InvokeAsync(http, async context =>
            {
                Interlocked.Increment(ref forwarded);
                await answers.Task;
                context.Response.StatusCode = 401;
            });
        }).ToList();
        answers.SetResult();
        await Task.WhenAll(burst);
        forwarded.Should().Be(GitPasswordGuard.PerAccount);
    }

    [Theory]
    [InlineData("Basic not-base64!", "")]
    [InlineData("token abc", null)]
    [InlineData("Bearer abc", null)]
    [InlineData("", null)]
    public void Reads_the_account_of_a_basic_credential_only(string header, string? account) =>
        GitPasswordGuard.AccountOf(header).Should().Be(account);

    [Fact]
    public void The_sign_in_callbacks_are_the_paths_counted_before_authentication()
    {
        foreach (var path in new[] { EdgeAuthentication.CallbackPath, SiteAuthentication.CallbackPath, PreviewAuthentication.CallbackPath })
        {
            EdgeRateLimiting.IsSignInCallback(path).Should().BeTrue();
            EdgeRateLimiting.IsSignInCallback(path.ToUpperInvariant()).Should().BeTrue("the handlers match any letter case");
        }
        EdgeRateLimiting.IsSignInCallback("/api/content").Should().BeFalse();
    }

    private async Task<(int Status, bool Forwarded)> SendAsync(string? account, string address, int answer, string path = "/api/v1/user", string password = "guess")
    {
        var http = Request(account, address, password);
        http.Request.Path = path;
        var forwarded = false;
        await _guard.InvokeAsync(http, context =>
        {
            forwarded = true;
            context.Response.StatusCode = answer;
            return Task.CompletedTask;
        });
        return (http.Response.StatusCode, forwarded);
    }

    private static DefaultHttpContext Request(string? account, string address, string password = "guess")
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        http.Request.Method = "GET";
        http.Request.Path = "/api/v1/user";
        if (account is not null)
        {
            http.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account}:{password}"));
        }
        return http;
    }

    public void Dispose() => _guard.Dispose();
}
