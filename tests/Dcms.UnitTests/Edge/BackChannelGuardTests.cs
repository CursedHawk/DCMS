using Dcms.Edge;
using Dcms.Edge.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.UnitTests.Edge;

/// <summary>
/// The service-only paths on the admin, git and auth hosts, and everything the guard must leave
/// alone. Hosts are <see cref="EdgeOptions"/>' defaults.
/// </summary>
public class BackChannelGuardTests
{
    [Theory]
    [InlineData("admin.highgeek.eu", "/api/internal/git/webhook")]
    [InlineData("admin.highgeek.eu", "/API/Internal/alerts")]
    [InlineData("ADMIN.highgeek.eu", "/api/internal/functions/invoke")]
    [InlineData("git.highgeek.eu", "/api/internal/hook/post-receive/owner/repo")]
    [InlineData("auth.highgeek.eu", "/edge/login-sessions/abc")]
    [InlineData("auth.highgeek.eu", "/api/realm-directory/people")]
    [InlineData("auth.highgeek.eu.", "/api/realms/00000000-0000-0000-0000-000000000000/users")]
    public async Task Refuses_service_only_paths_on_the_platform_hosts(string host, string path)
    {
        var (reached, context) = await Run(host, path);

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData("shop.tenant.example", "/api/internal/anything")] // a tenant's plugin instance named "internal"
    [InlineData("admin.highgeek.eu", "/api/admin/me")]
    [InlineData("admin.highgeek.eu", "/api/internalized")]
    [InlineData("admin.highgeek.eu", "/account/api/me")]
    [InlineData("auth.highgeek.eu", "/connect/token")]
    [InlineData("auth.highgeek.eu", "/account/login")]
    [InlineData("auth.highgeek.eu", "/.well-known/openid-configuration")]
    [InlineData("auth.highgeek.eu", "/.edge/signin")]
    [InlineData("auth.highgeek.eu", "/realm/acme/login")]
    [InlineData("auth.highgeek.eu", "/api/identity/users")]
    [InlineData("platform.highgeek.eu", "/api/identity/users")]
    [InlineData("git.highgeek.eu", "/api/v1/version")]
    [InlineData("git.highgeek.eu", "/owner/repo/info/refs")]
    public async Task Lets_everything_else_through(string host, string path)
    {
        var (reached, context) = await Run(host, path);

        reached.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    private static async Task<(bool Reached, HttpContext Context)> Run(string host, string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(host);
        context.Request.Path = path;

        var services = new ServiceCollection();
        services.Configure<EdgeOptions>(_ => { });

        var reached = false;
        var app = new ApplicationBuilder(services.BuildServiceProvider());
        app.UseBackChannelGuard();
        app.Run(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        });

        await app.Build()(context);
        return (reached, context);
    }
}
