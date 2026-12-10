using Dcms.AdminApi.Environments.Config;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0045 part 2: a solution's own words about its variables travel in its manifest.</summary>
public sealed class SolutionManifestTests
{
    [Fact]
    public void Variables_carry_their_description_and_a_plain_ones_default_never_a_secrets()
    {
        const string json = """{"COMPANY": {"description": "Shown on payslips", "default": "Acme"}, "TOKEN": {"description": "Payroll API", "default": "leak"}}""";
        var described = SolutionManifest.Describe([new("COMPANY", false), new("TOKEN", true), new("REGION", false)], json);

        described.Should().Equal(
            new SolutionManifest.Variable("COMPANY", false, "Shown on payslips", "Acme"),
            new SolutionManifest.Variable("TOKEN", true, "Payroll API", null),
            new SolutionManifest.Variable("REGION", false));
    }

    [Fact]
    public void A_broken_explanation_is_no_explanation()
    {
        SolutionManifest.Describe([new("A", false, "stale", "x")], "{not json").Should().Equal(new SolutionManifest.Variable("A", false));
        SolutionManifest.Explanations(null).Should().BeEmpty();
    }
}
