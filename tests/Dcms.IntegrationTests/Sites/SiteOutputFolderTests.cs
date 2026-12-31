extern alias SiteBuilderApp;
using System.Text.Json.Nodes;
using ReactAppBuilder = SiteBuilderApp::Dcms.SiteBuilder.ReactAppBuilder;

namespace Dcms.IntegrationTests.Sites;

/// <summary>Which folder of a finished build is the site (ADR 0052). No containers.</summary>
public sealed class SiteOutputFolderTests : IDisposable
{
    private readonly string _dist = Directory.CreateTempSubdirectory("dcms-dist-").FullName;

    [Theory]
    [InlineData("", "index.html", "browser/index.html")] // What dist/ itself has comes first.
    [InlineData("browser", "browser/index.html", "server/server.mjs")]
    [InlineData("shop/browser", "shop/browser/index.html", "shop/3rdpartylicenses.txt")]
    [InlineData("", "shop/browser/index.html", "admin/browser/index.html")] // Two applications: not for DCMS to guess.
    [InlineData("", "assets/a.js", "about.html")]
    public void The_site_is_the_folder_with_the_page_in_it(string expected, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_dist, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
        ReactAppBuilder.OutputFolder(_dist).Should().Be(expected.Length == 0 ? _dist : Path.Combine(_dist, expected));
    }

    [Theory]
    [InlineData("{}", "{'scripts':true,'styles':true,'fonts':false}")] // Angular's default is everything.
    [InlineData("{'optimization':true}", "{'scripts':true,'styles':true,'fonts':false}")]
    [InlineData("{'optimization':{'scripts':false,'fonts':{'inline':true}}}", "{'scripts':false,'fonts':false}")]
    [InlineData("{'optimization':{'scripts':true}}", null)]
    [InlineData("{'optimization':false}", null)]
    public async Task An_Angular_build_does_not_fetch_web_fonts(string options, string? expected)
    {
        var ct = TestContext.Current.CancellationToken;
        static string Json(string text) => text.Replace('\'', '"');
        var path = Path.Combine(_dist, "angular.json");
        var before = Json($"/* A comment. */ {{'projects':{{'shop':{{'architect':{{'build':{{'options':{options},'configurations':{{'development':{{'optimization':false}}}}}}}}}}}}}}");
        await File.WriteAllTextAsync(path, before, ct);

        await ReactAppBuilder.KeepFontLinksAsync(_dist, new(), ct);

        var after = await File.ReadAllTextAsync(path, ct);
        if (expected is null)
        {
            after.Should().Be(before);
            return;
        }
        var build = JsonNode.Parse(after)!["projects"]!["shop"]!["architect"]!["build"]!;
        build["options"]!["optimization"]!.ToJsonString().Should().Be(Json(expected));
        build["configurations"]!["development"]!["optimization"]!.GetValue<bool>().Should().BeFalse();
    }

    public void Dispose() => Directory.Delete(_dist, recursive: true);
}
