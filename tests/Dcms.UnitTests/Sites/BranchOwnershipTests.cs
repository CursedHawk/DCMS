using Dcms.AdminApi.Sites.Git;

namespace Dcms.UnitTests.Sites;

/// <summary>ADR 0045: each environment changes only its own code in a repository environments share.</summary>
public class BranchOwnershipTests
{
    private static readonly string[] Envs = ["development", "staging"];

    private static BranchOwnership Production() =>
        new("release", null, new HashSet<string> { "preview" }, new HashSet<string> { "env/staging", "staging/demo" }, Envs);

    private static BranchOwnership Development() =>
        new("env/development", "development", new HashSet<string>(), new HashSet<string> { "release", "preview" }, ["staging"]);

    [Fact]
    public void Production_owns_its_live_and_publishing_branches_and_every_unprefixed_name()
    {
        var p = Production();
        p.Owns("release").Should().BeTrue();
        p.Owns("main").Should().BeTrue();
        p.Owns("feature/login").Should().BeTrue();
        p.Owns("preview").Should().BeTrue();
        p.Owns("import/old/x").Should().BeTrue("no environment is named old any more");
    }

    [Fact]
    public void Production_owns_nothing_of_another_environment()
    {
        var p = Production();
        p.Owns("env/development").Should().BeFalse();
        p.Owns("development/main").Should().BeFalse();
        p.Owns("import/development/x").Should().BeFalse();
        p.Owns("staging/demo").Should().BeFalse();
    }

    [Fact]
    public void Another_environment_owns_only_its_namespace_and_live_branch()
    {
        var d = Development();
        d.Owns("env/development").Should().BeTrue();
        d.Owns("development/main").Should().BeTrue();
        d.Owns("import/development/old").Should().BeTrue();
        d.Owns("main").Should().BeFalse();
        d.Owns("release").Should().BeFalse();
        d.Owns("env/staging").Should().BeFalse();
        d.Owns("staging/x").Should().BeFalse();
        d.Owns("preview").Should().BeFalse();
    }

    [Fact]
    public void A_new_branch_lands_in_the_environments_namespace()
    {
        Development().NameFor("login").Should().Be("development/login");
        Development().NameFor("development/login").Should().Be("development/login");
        Production().NameFor("login").Should().Be("login");
    }
}
