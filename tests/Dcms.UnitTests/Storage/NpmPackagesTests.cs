using System.Net;
using System.Text;
using Dcms.Shared.Storage.Packages;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dcms.UnitTests.Storage;

public class NpmPackagesTests
{
    private static IEnumerable<(string, string)> Read(string file, string text) =>
        LockedVersions.Read(name => name == file ? text : null).Select(p => (p.Name, p.Version));

    [Fact]
    public async Task Without_a_lockfile_an_editor_gets_what_npm_would_pick()
    {
        static string Doc(string name, string latest, params (string Version, string Dependencies)[] versions) =>
            $$"""{ "dist-tags": { "latest": "{{latest}}" }, "versions": { {{string.Join(",", versions.Select(v => $$"""
                "{{v.Version}}": { "dependencies": {{v.Dependencies}}, "dist": { "tarball": "https://registry.npmjs.org/{{name}}/-/{{name}}-{{v.Version}}.tgz", "integrity": "sha512-{{Convert.ToBase64String(new byte[64])}}" } }
                """))}} } }""";
        var npm = new NpmRegistry(new Registry(new Dictionary<string, string>
        {
            ["/router"] = Doc("router", "8.0.0", ("7.1.0", """{ "cookie": "^1.0.0" }"""), ("8.0.0", "{}")),
            ["/cookie"] = Doc("cookie", "2.0.0", ("1.0.0", "{}"), ("1.1.0", "{}"), ("2.0.0", "{}")),
            ["/tagged"] = Doc("tagged", "3.0.0", ("3.0.0", """{ "cookie": "2.0.0" }""")),
            ["/@types%2fgtag"] = Doc("gtag", "1.0.0", ("1.0.0", "{}")),
        }));

        var found = await npm.BrowserAsync(new Dictionary<string, string>
        {
            ["package.json"] = """
                { "dependencies": { "react": "19.0.0", "router": "^7.0.0", "tagged": "latest", "mine": "git+https://example.com/x.git" },
                  "devDependencies": { "vite": "6.0.0", "@types/gtag": "*" } }
                """,
        }, new HashSet<string> { "react" }, TestContext.Current.CancellationToken);

        found.Select(p => (p.Path, p.Version)).Should().BeEquivalentTo([
            ("node_modules/router", "7.1.0"), ("node_modules/tagged", "3.0.0"), ("node_modules/@types/gtag", "1.0.0"),
            ("node_modules/cookie", "1.1.0"), ("node_modules/tagged/node_modules/cookie", "2.0.0"),
        ], "build tools and what is not from the registry are left out");
        found.Take(3).Should().OnlyContain(p => p.Name != "cookie", "what the site imports itself comes first");
    }

    private sealed class Registry(IReadOnlyDictionary<string, string> documents) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(documents.TryGetValue(request.RequestUri!.AbsolutePath, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    [Fact]
    public void Every_lockfile_gives_its_names_and_versions()
    {
        Read(LockedVersions.Pnpm, """
            lockfileVersion: '9.0'
            importers:
              .:
                dependencies:
                  react:
                    specifier: ^19.0.0
                    version: 19.1.0
            packages:

              '@babel/core@7.24.0':
                resolution: {integrity: sha512-x}

              react-dom@19.1.0:
                resolution: {integrity: sha512-x}

            snapshots:

              react-dom@19.1.0(react@19.1.0):
                dependencies:
                  react: 19.1.0
            """).Should().BeEquivalentTo([("@babel/core", "7.24.0"), ("react-dom", "19.1.0")]);
        Read(LockedVersions.Pnpm, "packages:\n\n  /@babel/core@7.24.0:\n    dev: true\n\n  /ms@2.1.3:\n")
            .Should().BeEquivalentTo([("@babel/core", "7.24.0"), ("ms", "2.1.3")], "version 6 has a leading slash");
        Read(LockedVersions.Yarn, """
            # yarn lockfile v1

            "@babel/core@^7.0.0", "@babel/core@^7.1.0":
              version "7.24.0"
              resolved "https://registry.yarnpkg.com/x"
              dependencies:
                ms "^2.0.0"

            ms@^2.0.0:
              version "2.1.3"
            """).Should().BeEquivalentTo([("@babel/core", "7.24.0"), ("ms", "2.1.3")]);
        Read(LockedVersions.Yarn, "__metadata:\n  version: 8\n\n\"ms@npm:^2.0.0\":\n  version: 2.1.3\n  resolution: \"ms@npm:2.1.3\"\n")
            .Should().Contain(("ms", "2.1.3"), "yarn 2 and later write YAML");
        Read(NpmLock.Lockfile, """
            { "packages": {
              "": { "version": "1.0.0" },
              "node_modules/ms": { "version": "2.1.3" },
              "node_modules/a/node_modules/@s/b": { "version": "1.0.0" },
              "node_modules/alias": { "name": "real", "version": "3.0.0" },
              "node_modules/linked": { "link": true }
            } }
            """).Should().BeEquivalentTo([("ms", "2.1.3"), ("@s/b", "1.0.0"), ("real", "3.0.0")]);
        Read(LockedVersions.Yarn, "\"ms@npm:evil@^1.0.0\":\n  version \"1.0.0\"\n  resolved \"https://registry.yarnpkg.com/@s%2fevil/-/evil-1.0.0.tgz#abc\"\n")
            .Should().BeEquivalentTo([("@s/evil", "1.0.0")], "an alias is checked by what it installs");
        Read(LockedVersions.Yarn, "\"ms@npm:evil@^1.0.0\":\n  version: 1.0.0\n  resolution: \"evil@npm:1.0.0\"\n")
            .Should().BeEquivalentTo([("evil", "1.0.0")]);
        Read(NpmLock.Lockfile, """{ "packages": { "node_modules/ms": { "version": "1.0.0", "resolved": "https://registry.npmjs.org/evil/-/evil-1.0.0.tgz" } } }""")
            .Should().BeEquivalentTo([("evil", "1.0.0")]);
        Read(NpmLock.Lockfile, "not json").Should().BeEmpty();
        LockedVersions.Read(_ => null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("^1.2.3", true)]
    [InlineData(">=1 <2 || 3.x", true)]
    [InlineData("next", true)]
    [InlineData("git+https://example.com/x.git", false)]
    [InlineData("https://example.com/x.tgz", false)]
    [InlineData("file:../x", false)]
    [InlineData("npm:other@1.0.0", false)]
    [InlineData("owner/repo", false)]
    [InlineData(" ", false)]
    public void Only_versions_ranges_and_tags_are_specs(string spec, bool allowed) => NpmRegistry.IsSpec(spec).Should().Be(allowed);

    [Theory]
    [InlineData("@mui/material", true)]
    [InlineData("swiper", true)]
    [InlineData("../etc", false)]
    [InlineData("a b", false)]
    [InlineData("--force", true)] // a legal name's characters: it is only ever a JSON key, never an argument
    [InlineData("UPPER", false)]
    public void Names_are_the_registrys(string name, bool allowed) => NpmRegistry.IsName(name).Should().Be(allowed);

    [Fact]
    public async Task Malware_is_told_from_an_ordinary_advisory_and_comes_first()
    {
        var found = await Advisories("""
            {
              "lodash": [{ "id": 1, "url": "https://a/1", "title": "Pollution", "severity": "high", "vulnerable_versions": "<4.17.21", "cwe": ["CWE-1321"] }],
              "flatmap-stream": [{ "id": 2, "url": "https://a/2", "title": "Malicious", "severity": "low", "vulnerable_versions": ">=0", "cwe": ["CWE-506"] }]
            }
            """).CheckAsync([new("lodash", "4.17.20"), new("lodash", "4.17.21"), new("flatmap-stream", "0.1.1", Dev: true)], CancellationToken.None);

        found!.Select(a => (a.Name, a.Version, a.Malware, a.Dev)).Should().Equal(("flatmap-stream", "0.1.1", true, true), ("lodash", "4.17.20", false, false));
    }

    [Fact]
    public async Task An_advisory_service_that_is_down_is_not_a_clean_answer()
    {
        (await Advisories("oops", HttpStatusCode.BadGateway).CheckAsync([new("ms", "2.1.3")], CancellationToken.None)).Should().BeNull();
        (await Advisories("not json").CheckAsync([new("ms", "2.1.3")], CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void An_editor_gets_what_the_site_imports_declared_packages_first()
    {
        const string From = "\"resolved\": \"https://registry.npmjs.org/x.tgz\", \"integrity\": \"sha512-AAAA\"";
        NpmLock.Browser(new Dictionary<string, string>
        {
            [NpmLock.Lockfile] = $$"""
                { "packages": {
                  "": { "dependencies": { "swiper": "1.0.0" }, "devDependencies": { "vite": "8.0.0", "@types/d3": "7.0.0" } },
                  "node_modules/a-dep": { "version": "1.0.0", {{From}} },
                  "node_modules/swiper": { "version": "1.0.0", {{From}} },
                  "node_modules/vite": { "version": "8.0.0", "dev": true, {{From}} },
                  "node_modules/@types/d3": { "version": "7.0.0", "dev": true, {{From}} },
                  "node_modules/elsewhere": { "version": "1.0.0", "resolved": "http://10.0.0.1/x.tgz", "integrity": "sha512-AAAA" }
                } }
                """,
        }).Select(p => p.Name).Should().Equal("swiper", "@types/d3", "a-dep");
    }

    private static NpmAdvisories Advisories(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new Stub(body, status), NullLogger<NpmAdvisories>.Instance);

    private sealed class Stub(string body, HttpStatusCode status) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
