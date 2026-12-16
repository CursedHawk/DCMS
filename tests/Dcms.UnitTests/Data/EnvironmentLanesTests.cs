using Dcms.Shared.Data.Tenancy;

namespace Dcms.UnitTests.Data;

/// <summary>ADR 0046: which stage of another lane a stage (or a feature of it) pairs with.</summary>
public class EnvironmentLanesTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Hr = Guid.NewGuid();

    private static TenantEnvironment Stage(string name, int order, Guid? lane = null) =>
        new() { Id = name == "production" ? Tenant : Guid.NewGuid(), TenantId = Tenant, Name = name, Order = order, LaneId = lane };

    [Fact]
    public void Stages_pair_by_distance_from_live_and_clamp_to_the_first()
    {
        var (dev, staging, prod) = (Stage("development", -2), Stage("staging", -1), Stage("production", 0));
        var (hrDev, hrLive) = (Stage("hr-dev", -1, Hr), Stage("hr-live", 0, Hr));
        var feature = new TenantEnvironment
        {
            Id = Guid.NewGuid(), TenantId = Tenant, Name = "dev-fix", Purpose = EnvironmentPurpose.Feature, ForkedFrom = dev.Id, Order = -2,
        };
        IReadOnlyList<TenantEnvironment> all = [dev, staging, prod, hrDev, hrLive, feature];

        EnvironmentLanes.Paired(all, prod, Hr).Should().BeSameAs(hrLive);
        EnvironmentLanes.Paired(all, staging, Hr).Should().BeSameAs(hrDev);
        EnvironmentLanes.Paired(all, dev, Hr).Should().BeSameAs(hrDev, "the service lane is shorter: its first stage");
        EnvironmentLanes.Paired(all, feature, Hr).Should().BeSameAs(hrDev, "a feature pairs as the stage it branched from");
        EnvironmentLanes.Paired(all, hrDev, Tenant).Should().BeSameAs(staging);
        EnvironmentLanes.Paired(all, prod, Guid.NewGuid()).Should().BeNull("a lane with no stages pairs with nothing");
        EnvironmentLanes.OutsideLane(all, prod, [staging.Id]).Should().BeNull();
        EnvironmentLanes.OutsideLane(all, prod, [hrLive.Id]).Should().BeSameAs(hrLive);
    }
}
