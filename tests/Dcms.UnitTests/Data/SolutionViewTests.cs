using Dcms.Shared.Data.Tenancy;

namespace Dcms.UnitTests.Data;

/// <summary>A solution's view of an environment (ADR 0045) carries the solution's pipeline there, never an easier one.</summary>
public class SolutionViewTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    [Theory]
    [InlineData(2, 0, 2)]
    [InlineData(1, 3, 3)]
    [InlineData(0, 0, 0)]
    public void A_solution_deploys_with_at_least_the_environments_own_approvals(int environment, int solution, int expected)
    {
        var env = new TenantEnvironment { Id = Tenant, TenantId = Tenant, Name = "production", RequiredApprovals = environment, Branch = "production", HeadCommit = "a" };
        var view = env.ForSolution(new Solution { Id = Guid.NewGuid(), TenantId = Tenant, UniqueName = "hr" },
            new SolutionEnvironment { Branch = "production", HeadCommit = "b", RequiredApprovals = solution });

        view.RequiredApprovals.Should().Be(expected);
        (view.HeadCommit, env.HeadCommit).Should().Be(("b", "a"), "a view is a copy: the environment keeps its own state");
        view.Solution!.UniqueName.Should().Be("hr");
    }
}
