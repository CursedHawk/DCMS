extern alias AdminApiApp;

using System.IO.Compression;
using System.Text.RegularExpressions;
using AdminApiApp::Dcms.AdminApi.ApiClientGen;

namespace Dcms.IntegrationTests.ApiClientGen;

/// <summary>
/// The starter templates, as a site receives them.
///
/// <para>What `pnpm build` cannot see: the package typechecks templates in place, while a site is
/// assembled from embedded resources. A file left out of the embed glob compiles in the workspace
/// and is simply missing in every new site — so these read the embedded copy.</para>
/// </summary>
public partial class SiteTemplatesTests
{
    private static readonly GeneratedFiles Generated = GeneratedLayer.Build(SampleTenant.Snapshot());

    private static readonly GeneratedFiles ForAngular = GeneratedLayer.Build(SampleTenant.Snapshot(), SiteFramework.Angular);

    private static GeneratedFiles GeneratedFor(string template) => SiteTemplates.FrameworkOf(template) == SiteFramework.Angular ? ForAngular : Generated;

    public static TheoryData<string> Templates() => new(SiteTemplates.Ids);

    /// <summary>The Mode B starters: hand-written React projects, as opposed to the Mode D scaffold.</summary>
    public static TheoryData<string> ModeBTemplates() => new(SiteTemplates.Ids.Where(id => id is not (SiteTemplates.VisualId or SiteTemplates.AngularId)));

    [Theory]
    [MemberData(nameof(ModeBTemplates))]
    public void Materialises_a_complete_project(string template)
    {
        var files = SiteTemplates.Materialize(template, Generated);

        foreach (var required in new[]
                 {
                     "index.html", "package.json", "tsconfig.json", "vite.config.ts", ".gitignore", ".env.example",
                     "AGENTS.md", "README.md", "src/main.tsx", "src/App.tsx", "src/site.ts", "src/styles.css",
                     "src/styles/tokens.css", "src/styles/base.css", "src/lib/api.ts", "src/lib/useApi.ts",
                     "src/api/index.ts", "src/api/API.md", "src/api/manifest.json", "src/dcms/index.ts", "openapi.json",
                 })
        {
            Assert.True(files.ContainsKey(required), $"{template} is missing {required}");
        }

        // The tenant's own client, not the package's fixture.
        Assert.Equal(Generated.Files["src/api/index.ts"], files["src/api/index.ts"]);
        // A hosted site reaches its API same-origin; a baked-in domain would break on a domain change.
        Assert.False(files.ContainsKey(".env"));
        Assert.Contains("\"vite\": \"6.4.6\"", files["package.json"]);
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void Every_relative_import_resolves_inside_the_site(string template)
    {
        var files = SiteTemplates.Materialize(template, GeneratedFor(template));
        var missing = new List<string>();

        foreach (var (path, content) in files.Where(f => f.Key.StartsWith("src/", StringComparison.Ordinal)))
        {
            var imports = path.EndsWith(".css", StringComparison.Ordinal)
                ? CssImport().Matches(content).Select(m => m.Groups[1].Value)
                : path.EndsWith(".ts", StringComparison.Ordinal) || path.EndsWith(".tsx", StringComparison.Ordinal)
                    ? ModuleImport().Matches(content).Select(m => m.Groups[1].Value)
                    : [];

            foreach (var spec in imports.Where(s => s.StartsWith("./", StringComparison.Ordinal) || s.StartsWith("../", StringComparison.Ordinal)))
            {
                var target = Normalize(Path.GetDirectoryName(path)!.Replace('\\', '/'), spec);
                string[] candidates = [target, $"{target}.ts", $"{target}.tsx", $"{target}/index.ts", $"{target}/index.tsx"];
                if (!candidates.Any(files.ContainsKey))
                {
                    missing.Add($"{path} → {spec}");
                }
            }
        }

        Assert.True(missing.Count == 0, $"{template}: unresolved imports:\n{string.Join('\n', missing)}");
    }

    [Theory]
    [MemberData(nameof(ModeBTemplates))]
    public void Tells_the_agent_what_it_must_not_edit_and_where_to_look(string template)
    {
        var guide = SiteTemplates.Materialize(template, Generated)["AGENTS.md"];

        Assert.Contains("src/api/API.md", guide);
        Assert.Contains("`src/api/`", guide);
        Assert.Contains("`src/dcms/`", guide);
        Assert.Contains("useApi", guide);
        Assert.Contains("tokens.css", guide);
    }

    [Fact]
    public void The_Angular_starter_is_a_complete_project_without_React_in_it()
    {
        var files = SiteTemplates.Materialize(SiteTemplates.AngularId, ForAngular);

        foreach (var required in new[]
                 {
                     "angular.json", "package.json", "package-lock.json", "tsconfig.json", "tsconfig.app.json", ".gitignore", "AGENTS.md", "README.md",
                     "public/robots.txt", "src/index.html", "src/main.ts", "src/app/app.ts", "src/app/app.html", "src/site.ts", "src/styles.css",
                     "src/styles/tokens.css", "src/styles/base.css", "src/lib/api.ts", "src/lib/content.ts",
                     "src/api/index.ts", "src/dcms/index.ts", "src/dcms/analytics.ts", "src/dcms/access-core.ts", "openapi.json",
                 })
        {
            Assert.True(files.ContainsKey(required), $"angular is missing {required}");
        }
        Assert.DoesNotContain(files, f => f.Key.EndsWith(".tsx", StringComparison.Ordinal) || f.Value.Contains("from 'react'", StringComparison.Ordinal));
        Assert.Equal(ForAngular.Files["src/dcms/access.ts"], files["src/dcms/access.ts"]);
        Assert.NotEqual(Generated.Fingerprint, ForAngular.Fingerprint);

        // What the release build relies on: straight into dist/, and nothing fetched while it runs.
        Assert.Contains("\"outputPath\": { \"base\": \"dist\", \"browser\": \"\" }", files["angular.json"]);
        Assert.Contains("\"fonts\": false", files["angular.json"]);

        Assert.Contains("src/api/API.md", files["AGENTS.md"]);
        Assert.Contains("`src/dcms/`", files["AGENTS.md"]);
    }

    [Fact]
    public void The_visual_scaffold_carries_the_runtime_and_the_tenant_client()
    {
        var files = SiteTemplates.Materialize(SiteTemplates.VisualId, Generated);

        foreach (var required in new[]
                 {
                     "index.html", "package.json", "tsconfig.json", "vite.config.ts", "AGENTS.md", "src/main.tsx",
                     "src/api/index.ts", "src/dcms/index.ts", "openapi.json",
                     "src/dcms/runtime/index.ts", "src/dcms/runtime/app.tsx", "src/dcms/runtime/vite.ts",
                     SiteRuntimeLayer.ManifestPath,
                 })
        {
            Assert.True(files.ContainsKey(required), $"visual is missing {required}");
        }

        // Only what ships: the runtime's tests stay in the workspace.
        Assert.DoesNotContain(files.Keys, p => p.StartsWith(SiteRuntimeLayer.Root, StringComparison.Ordinal) && p.Contains(".test."));
        // The scaffold's own template typecheck lists react-router at the version the runtime is built against.
        Assert.Contains("\"react-router\": \"7.18.5\"", files["package.json"]);
        Assert.Contains("dcmsRoutes", files["vite.config.ts"]);
        Assert.Contains("dcms/pages", files["AGENTS.md"]);
    }

    [Fact]
    public void The_runtime_layer_lists_every_file_it_owns_and_owns_nothing_outside_its_folder()
    {
        var layer = SiteRuntimeLayer.Files;
        Assert.All(layer.Files.Keys, p => Assert.StartsWith(SiteRuntimeLayer.Root, p));
        Assert.True(layer.Files.Count > 10, "the runtime embed glob matched almost nothing");

        var manifest = System.Text.Json.JsonDocument.Parse(layer.Files[SiteRuntimeLayer.ManifestPath]).RootElement;
        Assert.Equal(layer.Fingerprint, manifest.GetProperty("fingerprint").GetString());
        Assert.Equal(
            layer.Files.Keys.Order(StringComparer.Ordinal),
            manifest.GetProperty("files").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal));
        // Under src/dcms/, so the generated-path rules that keep authors' hands off DCMS files apply.
        Assert.All(layer.Files.Keys, p => Assert.True(GeneratedLayer.Owns(p)));
    }

    [Fact]
    public void The_download_is_the_content_template_with_an_env_for_local_development()
    {
        var zip = SiteTemplates.BuildDownload(SampleTenant.Snapshot(), Generated);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var entries = archive.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());

        Assert.Contains("src/routes.tsx", entries.Keys);
        Assert.Equal("VITE_API_BASE_URL=https://acme.example\n", entries[".env"]);
    }

    [Fact]
    public void Refuses_a_template_that_does_not_exist()
    {
        Assert.False(SiteTemplates.Exists("../shared"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SiteTemplates.Materialize("starter", Generated));
    }

    private static string Normalize(string dir, string spec)
    {
        var parts = dir.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var part in spec.Split('/'))
        {
            if (part == "..") parts.RemoveAt(parts.Count - 1);
            else if (part != ".") parts.Add(part);
        }
        return string.Join('/', parts);
    }

    [GeneratedRegex("""(?:from|import)\s+['"]([^'"]+)['"]""")]
    private static partial Regex ModuleImport();

    [GeneratedRegex("""@import\s+['"]([^'"]+)['"]""")]
    private static partial Regex CssImport();
}
