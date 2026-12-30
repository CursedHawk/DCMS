extern alias SiteBuilderApp;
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

    public void Dispose() => Directory.Delete(_dist, recursive: true);
}
