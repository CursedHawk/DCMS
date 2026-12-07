using System.Security.Claims;
using Dcms.Edge;
using Dcms.Edge.Protection;
using Dcms.Shared.Data.Platform;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.UnitTests.Data;

/// <summary>The announcement's audience and what maintenance mode refuses (ADR 0043).</summary>
public sealed class PlatformNoticeTests
{
    private static PlatformSettingsSnapshot Settings(params (string Key, string Json)[] rows)
    {
        var s = new PlatformSettingsSnapshot();
        s.Replace(rows);
        return s;
    }

    [Fact]
    public void Nothing_set_is_no_notice()
    {
        PlatformNotice.For(Settings(), "acme").Should().BeNull();
    }

    [Fact]
    public void A_targeted_announcement_reaches_its_workspaces_and_the_console_only()
    {
        var s = Settings((PlatformSettings.NoticeMessage, "\"Upgrade tonight\""), (PlatformSettings.NoticeTenants, "[\"acme\"]"));

        PlatformNotice.For(s, "ACME")!.Message.Should().Be("Upgrade tonight");
        PlatformNotice.For(s, "globex").Should().BeNull();
        PlatformNotice.For(s, null).Should().BeNull();
        PlatformNotice.For(s, null, console: true)!.Message.Should().Be("Upgrade tonight");
    }

    [Fact]
    public void Maintenance_shows_everywhere_without_the_announcement_it_does_not_target()
    {
        var s = Settings((PlatformSettings.MaintenanceEnabled, "true"),
            (PlatformSettings.NoticeMessage, "\"Only acme\""), (PlatformSettings.NoticeTenants, "[\"acme\"]"));

        var notice = PlatformNotice.For(s, "globex")!;
        notice.Maintenance.Should().BeTrue();
        notice.Message.Should().BeNull();
    }

    [Theory]
    [InlineData("POST", "admin.highgeek.eu", "/api/admin/sites", false, true)]
    [InlineData("PUT", "acme.example.com", "/api/forms/submit", false, true)]
    [InlineData("GET", "admin.highgeek.eu", "/api/admin/sites", false, false)]
    [InlineData("POST", "platform.highgeek.eu", "/api/platform/settings", false, false)]
    [InlineData("POST", "admin.highgeek.eu", "/account/login", false, false)]
    [InlineData("POST", "admin.highgeek.eu", "/connect/token", false, false)]
    [InlineData("POST", "acme.example.com", "/.edge/site/signout", false, false)]
    [InlineData("POST", "admin.highgeek.eu", "/api/admin/sites", true, false)]
    public void Maintenance_refuses_changes_but_not_reads_sign_in_the_console_or_superadmins(
        string method, string host, string path, bool superAdmin, bool refused)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Host = new HostString(host);
        http.Request.Path = path;
        if (superAdmin) http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("role", "SuperAdmin")], "test"));

        Maintenance.Refuses(http, Settings((PlatformSettings.MaintenanceEnabled, "true")), new EdgeOptions()).Should().Be(refused);
        Maintenance.Refuses(http, Settings(), new EdgeOptions()).Should().BeFalse();
    }

    [Fact]
    public async Task The_middleware_answers_a_refused_change_with_503_and_the_platforms_message()
    {
        var settings = Settings((PlatformSettings.MaintenanceEnabled, "true"), (PlatformSettings.MaintenanceMessage, "\"Back at noon.\""));
        var services = new ServiceCollection()
            .AddSingleton<IPlatformSettings>(settings)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new EdgeOptions()))
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseMaintenanceMode();
        app.Run(http => { http.Response.StatusCode = StatusCodes.Status204NoContent; return Task.CompletedTask; });
        var pipeline = app.Build();

        async Task<HttpContext> Send(string method)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Method = method;
            http.Request.Host = new HostString("admin.highgeek.eu");
            http.Request.Path = "/api/admin/sites";
            http.Response.Body = new MemoryStream();
            await pipeline(http);
            return http;
        }

        var refused = await Send("POST");
        refused.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        refused.Response.Headers.RetryAfter.ToString().Should().Be("300");
        refused.Response.Body.Position = 0;
        (await new StreamReader(refused.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Contain("Back at noon.").And.Contain("\"maintenance\":true");

        (await Send("GET")).Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
    }
}
