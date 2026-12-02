using Dcms.Shared.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Dcms.UnitTests.Hosting;

/// <summary>
/// The hardening headers every service sends, and a Content-Security-Policy only when one is
/// configured: an empty policy would be no policy, sent as if it were one.
/// </summary>
public class SecurityHeadersTests
{
    private static async Task<IHeaderDictionary> HeadersAsync(string? csp)
    {
        var builder = WebApplication.CreateSlimBuilder();
        if (csp is not null)
        {
            builder.Configuration["Security:ContentSecurityPolicy"] = csp;
        }
        await using var app = builder.Build();
        app.UseDcmsSecurityHeaders();
        app.Run(_ => Task.CompletedTask);

        var context = new DefaultHttpContext();
        await ((IApplicationBuilder)app).Build()(context);
        return context.Response.Headers;
    }

    [Fact]
    public async Task Sends_the_hardening_headers_and_the_configured_policy()
    {
        var headers = await HeadersAsync("default-src 'self'");

        headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        headers.XFrameOptions.ToString().Should().Be("DENY");
        headers["Referrer-Policy"].ToString().Should().Be("strict-origin-when-cross-origin");
        headers.ContentSecurityPolicy.ToString().Should().Be("default-src 'self'");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Sends_no_policy_when_none_is_configured(string? csp)
        => (await HeadersAsync(csp)).ContainsKey("Content-Security-Policy").Should().BeFalse();
}
