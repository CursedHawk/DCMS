extern alias SiteBuilderApp;
using System.Text.Json.Nodes;
using Dcms.Shared.Contracts.Sites;
using Dcms.Shared.Storage.Packages;
using SiteLock = SiteBuilderApp::Dcms.SiteBuilder.SiteLock;

namespace Dcms.IntegrationTests.Sites;

/// <summary>What npm is asked, and what is made of its answer (ADR 0051). No containers and no npm.</summary>
public sealed class SiteLockTests
{
    private const string Manifest = """{ "name": "site", "dependencies": { "zod": "^4.0.0", "ms": "2.0.0" }, "devDependencies": { "vite": "8.0.0" } }""";
    private const string Lock = """
        { "packages": { "": { "dependencies": { "zod": "^4.0.0", "ms": "2.0.0" } },
          "node_modules/zod": { "version": "4.1.0" }, "node_modules/ms": { "version": "2.0.0" }, "node_modules/vite": { "version": "8.0.0" } } }
        """;

    [Fact]
    public void Changes_are_put_to_npm_together_and_a_changed_package_is_chosen_anew()
    {
        var asked = SiteLock.Prepare(new PackageLockRequest(Manifest, Lock,
            [new("swiper"), new("zod", "^4.0.0"), new("ms", Remove: true), new("vite", "9.0.0"), new("@types/d3", Dev: true)]));

        var manifest = JsonNode.Parse(asked.Manifest)!;
        manifest["dependencies"]!.ToJsonString().Should().Be("""{"swiper":"latest","zod":"^4.0.0"}""");
        manifest["devDependencies"]!.ToJsonString().Should().Be("""{"@types/d3":"latest","vite":"9.0.0"}""", "a package stays in the section it is in");
        var packages = JsonNode.Parse(asked.Lockfile)!["packages"]!.AsObject();
        packages.Should().NotContainKey("node_modules/zod", "npm would keep the locked version, which still fits").And.ContainKey("node_modules/ms");
    }

    [Fact]
    public void What_npm_chose_is_written_exactly_in_both_files()
    {
        var pinned = SiteLock.Pin(new PackageLockResult(
            """{ "dependencies": { "swiper": "latest", "zod": "^4.0.0" } }""",
            """{ "packages": { "": { "dependencies": { "swiper": "latest", "zod": "^4.0.0" } }, "node_modules/swiper": { "version": "14.5.0" } } }"""),
            [new("swiper")]);

        JsonNode.Parse(pinned.Manifest)!["dependencies"]!.ToJsonString().Should().Be("""{"swiper":"14.5.0","zod":"^4.0.0"}""");
        JsonNode.Parse(pinned.Lockfile)!["packages"]![""]!["dependencies"]!.ToJsonString().Should().Be("""{"swiper":"14.5.0","zod":"^4.0.0"}""");
    }

    [Fact]
    public void Nothing_but_the_registry_can_be_named()
    {
        foreach (var bad in new PackageChange[] { new("swiper", "git+https://example.com/x.git"), new("swiper", "npm:evil@1.0.0"), new("../x") })
        {
            ((Action)(() => SiteLock.Prepare(new PackageLockRequest(Manifest, null, [bad])))).Should().Throw<PackageException>();
        }
        ((Action)(() => SiteLock.Prepare(new PackageLockRequest("[]", null, [])))).Should().Throw<PackageException>();
    }

    [Fact]
    public void A_lock_that_cannot_be_checked_is_not_current()
    {
        SiteLock.IsCurrent(Lock).Should().BeTrue();
        SiteLock.IsCurrent("""{ "lockfileVersion": 1, "dependencies": { "ms": { "version": "2.0.0" } } }""").Should().BeFalse();
        SiteLock.IsCurrent("nonsense").Should().BeFalse();
    }

    [Theory]
    [InlineData("npm-shrinkwrap.json", true)]
    [InlineData("./npm-shrinkwrap.json", true)]
    [InlineData(".//.yarn/releases/yarn.cjs", true)]
    [InlineData("sub/.npmrc", true)]
    [InlineData("package-lock.json", false)]
    [InlineData("src/npm-shrinkwrap.json", false)]
    public void Files_that_would_steer_the_package_manager_never_reach_a_build(string path, bool forbidden) =>
        SiteBuilderApp::Dcms.SiteBuilder.ReactAppBuilder.IsForbiddenToolchainFile(path).Should().Be(forbidden);

    [Fact]
    public void A_failure_says_npms_reason_without_its_noise()
    {
        SiteLock.Problem("""
            npm error code ETARGET
            npm error notarget No matching version found for swiper@99.
            npm error A complete log of this run can be found in: /work/.npm/_logs/x.log
            """).Should().Be("notarget No matching version found for swiper@99.\nA version must have been published for three days before it can be chosen.");
    }
}
