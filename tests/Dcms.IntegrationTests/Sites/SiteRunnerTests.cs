extern alias SiteHostApp;
using Dcms.Shared.Sites;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiteRunner = SiteHostApp::Dcms.SiteHost.SiteRunner;

namespace Dcms.IntegrationTests.Sites;

/// <summary>The preview runner's address (ADR 0052): which hosts are one, and what is served there. No containers.</summary>
public sealed class SiteRunnerTests
{
    private const string Runner = "run-0123456789abcdef0123456789abcdef.dcms.highgeek.eu";

    [Theory]
    [InlineData(Runner, true)]
    [InlineData("RUN-0123456789ABCDEF0123456789ABCDEF.dcms.highgeek.eu:443", true)]
    [InlineData("run-short.dcms.highgeek.eu", false)]
    [InlineData("run-0123456789abcdef0123456789abcdef.evil.example", false)]
    [InlineData("run-0123456789abcdef0123456789abcdef.x.dcms.highgeek.eu", false)]
    [InlineData("audit-0123456789abcdef0123456789abcdef.dcms.highgeek.eu", false)]
    [InlineData("example.com", false)]
    public void Only_a_sites_own_address_under_the_managed_zone_is_a_runner(string host, bool runner) =>
        (DomainResolver.RunnerSite(host, "dcms.highgeek.eu") is not null).Should().Be(runner);

    [Fact]
    public async Task The_runner_is_isolated_framed_by_the_console_alone_and_told_nothing_of_the_visitor()
    {
        await using var files = await StartAsync(app => app.Run(async context =>
        {
            context.Response.Headers.XFrameOptions = "DENY";
            await context.Response.WriteAsync($"{context.Request.Path}|{context.Request.Headers.Cookie}|{context.Request.Headers["X-Dcms-Runner"]}");
        }));
        await using var host = await StartAsync(app =>
        {
            SiteRunner.UseSiteRunner(app, app.Configuration);
            app.Run(context => context.Response.WriteAsync("a site"));
        }, ("Services:AdminSpa", Address(files)), ("Sites:ConsoleOrigin", "https://console.example"));
        using var client = new HttpClient();

        using var runner = await SendAsync(client, HttpMethod.Get, host, Runner, "/assets/a.js");
        (await runner.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("/runner/assets/a.js||1");
        runner.Headers.Should().NotContainKey("X-Frame-Options");
        runner.Headers.GetValues("Content-Security-Policy").Single().Should().StartWith("frame-ancestors https://console.example;");
        runner.Headers.GetValues("Cross-Origin-Embedder-Policy").Single().Should().Be("require-corp");
        runner.Headers.GetValues("Cross-Origin-Resource-Policy").Single().Should().Be("cross-origin");

        using var written = await SendAsync(client, HttpMethod.Post, host, Runner, "/");
        written.StatusCode.Should().Be(System.Net.HttpStatusCode.MethodNotAllowed);
        using var other = await SendAsync(client, HttpMethod.Get, host, "example.com", "/assets/a.js");
        (await other.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("a site");
        other.Headers.Should().NotContainKey("Cross-Origin-Embedder-Policy");
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, WebApplication app, string host, string path)
    {
        var request = new HttpRequestMessage(method, Address(app) + path) { Headers = { Host = host } };
        request.Headers.Add("Cookie", "session=secret");
        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

    private static async Task<WebApplication> StartAsync(Action<WebApplication> pipeline, params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        foreach (var (key, value) in settings) builder.Configuration[key] = value;
        builder.Services.AddHttpForwarder();
        var app = builder.Build();
        pipeline(app);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
