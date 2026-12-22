using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Dcms.Cli;
using Xunit;

namespace Dcms.Cli.Tests;

/// <summary>`dcms publish` on a site whose release already has everything: built when nothing of it is live, else left.</summary>
public sealed class PublishTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dcms-publish").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Console(string? activeBuildId) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var body = request.RequestUri.AbsolutePath switch
            {
                "/api/admin/sites/s1/publish" => """{"released":false,"upToDate":true}""",
                "/api/admin/sites/s1/builds" => """{"buildId":"b1"}""",
                _ => JsonSerializer.Serialize(new { id = "s1", activeBuildId }),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private async Task<(string Said, List<string> Asked, string? Publishing)> PublishAsync(string? activeBuildId)
    {
        var config = new Config(Path.Combine(_root, "config"));
        config.WriteCredentials(new Credentials("https://console.invalid", "https://console.invalid/token", "t", null, long.MaxValue));
        var state = Path.Combine(_root, Sync.StateFile);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllBytes(state, JsonSerializer.SerializeToUtf8Bytes(
            new SyncState("https://console.invalid", "acme", "staging", "sites/s1", "careers", "staging/main", "abc", []), CliJson.Default.SyncState));
        using var console = new Console(activeBuildId);
        using var http = new HttpClient(console);
        var said = new StringWriter();
        (await new Commands(config, new Api(config, http, said), http, said, said, TextReader.Null, _root)
            .PublishAsync(".", said, TestContext.Current.CancellationToken)).Should().Be(0);
        return (said.ToString(), console.Asked, JsonSerializer.Deserialize(File.ReadAllBytes(state), CliJson.Default.SyncState)!.Publishing);
    }

    [Fact]
    public async Task Released_but_nothing_live_is_built()
    {
        var (said, asked, publishing) = await PublishAsync(null);
        asked.Should().Equal("POST /api/admin/sites/s1/publish?branch=staging%2Fmain", "GET /api/admin/sites/s1", "POST /api/admin/sites/s1/builds");
        said.Should().Contain("building it");
        publishing.Should().Be("b1", "`dcms builds --watch` follows it");
    }

    [Fact]
    public async Task Released_and_live_is_left_alone()
    {
        var (said, asked, _) = await PublishAsync("b0");
        asked.Should().NotContain(a => a.Contains("/builds"));
        said.Should().Contain("nothing to publish");
    }
}
