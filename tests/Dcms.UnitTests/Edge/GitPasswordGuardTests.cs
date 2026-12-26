using System.Net;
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

    private async Task<(int Status, bool Forwarded)> SendAsync(string? account, string address, int answer)
    {
        var http = Request(account, address);
        var forwarded = false;
        await _guard.InvokeAsync(http, context =>
        {
            forwarded = true;
            context.Response.StatusCode = answer;
            return Task.CompletedTask;
        });
        return (http.Response.StatusCode, forwarded);
    }

    private static DefaultHttpContext Request(string? account, string address)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        if (account is not null)
        {
            http.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(account + ":guess"));
        }
        return http;
    }

    public void Dispose() => _guard.Dispose();
}
