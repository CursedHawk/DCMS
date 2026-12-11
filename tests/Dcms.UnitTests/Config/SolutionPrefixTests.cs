using Dcms.AdminApi.Environments;

namespace Dcms.UnitTests.Config;

/// <summary>ADR 0045 S5: a publisher's prefix fits every kind it applies to.</summary>
public sealed class SolutionPrefixTests
{
    [Theory]
    [InlineData("plugins", "nw-crm", true)]
    [InlineData("plugins", "crm", false)]
    [InlineData("user-auth", "role:nw_viewer", true)]
    [InlineData("user-auth", "role:viewer", false)]
    [InlineData("user-auth", "api:crm", true)]
    [InlineData("dynamic-apps", "crm", true)]
    public void A_key_carries_the_prefix_with_a_dash_or_an_underscore(string kind, string key, bool carries) =>
        SolutionPrefix.Carries("nw", kind, key).Should().Be(carries);

    [Fact]
    public void A_site_users_role_is_offered_the_prefix_its_key_can_hold()
    {
        SolutionPrefix.Suggest("nw", "user-auth", "role:viewer").Should().Be("nw_viewer", "a role key takes letters, digits and _");
        SolutionPrefix.Suggest("nw", "plugins", "crm").Should().Be("nw-crm");
    }
}
