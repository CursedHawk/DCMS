using Dcms.Shared.Data.Tenancy;

namespace Dcms.UnitTests.Data;

public sealed class TenantLimitsTests
{
    [Fact]
    public void Every_limit_has_one_key_and_a_default_inside_its_range()
    {
        TenantLimits.All.Select(l => l.Key).Should().OnlyHaveUniqueItems();
        TenantLimits.All.Where(l => l.Default is not null)
            .Should().OnlyContain(l => l.Default >= l.Min && l.Default <= l.Max);
    }

    [Fact]
    public void An_override_must_be_a_known_limit_within_its_range()
    {
        TenantLimits.Validate(new Dictionary<string, long?> { ["no.such"] = 1 }).Should().Contain("no limit");
        TenantLimits.Validate(new Dictionary<string, long?> { [TenantLimits.Environments] = 0 }).Should().Contain("between 1 and 50");
        TenantLimits.Validate(new Dictionary<string, long?> { [TenantLimits.Environments] = 3, [TenantLimits.Sites] = null }).Should().BeNull();
    }

    [Fact]
    public void Only_overrides_are_stored_and_a_reset_drops_one()
    {
        TenantLimits.Serialize(new Dictionary<string, long?> { [TenantLimits.Environments] = 3, [TenantLimits.Sites] = null })
            .Should().Be("""{"workspace.environments":3}""");
        TenantLimits.Serialize(new Dictionary<string, long?> { [TenantLimits.Sites] = null }).Should().BeNull();
    }

    [Fact]
    public void Stored_overrides_keep_only_known_numeric_entries()
    {
        TenantLimits.Parse("""{"workspace.environments":3,"gone.limit":9,"ai.tokensPerDay":"lots"}""")
            .Should().Equal(new Dictionary<string, long> { [TenantLimits.Environments] = 3 });
        TenantLimits.Parse(null).Should().BeEmpty();
    }
}
