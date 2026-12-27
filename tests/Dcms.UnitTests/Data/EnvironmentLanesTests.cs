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

    /// <summary>ADR 0049: names front first, and after each what it takes from.</summary>
    [Theory]
    [InlineData("a,b,c,production", "a< b<a c<b production<c")]
    [InlineData("b,a,c,production", "b< a<b c<a production<c")]
    [InlineData("b,c,a,production", "b< c<b a<c production<a")]
    [InlineData("a,c,b,production", "a< c<a b<c production<b")]
    [InlineData("c,a,b,production", "c< a<c b<a production<b")]
    public void A_moved_stage_takes_from_the_one_now_before_it(string order, string routes) =>
        Route(Pipeline(), order).Should().Be(routes);

    [Fact]
    public void Routes_set_by_hand_stay_when_a_stage_moves()
    {
        // production also takes hotfixes straight from a; c was set to take nothing from b.
        var all = Pipeline();
        TenantEnvironment Of(string name) => all.Single(e => e.Name == name);
        Of("production").PromotesFrom = [Of("a").Id, Of("c").Id];
        Of("c").PromotesFrom = [];
        Route(all, "a,c,b,production").Should().Be("a< c< b<c production<a,b");
        // The one it already takes from comes before it: once, not twice.
        Route(all, "b,c,a,production").Should().Be("b< c< a<c production<a");
        // Another lane's stages and temporary environments are not part of it.
        EnvironmentLanes.Reorder(all, Tenant, [.. EnvironmentLanes.StagesOf(all, Tenant).Select(e => e.Id)])
            .Select(r => r.Order).Should().Equal(-3, -2, -1, 0);
    }

    private static List<TenantEnvironment> Pipeline()
    {
        var (a, b, c, production) = (Stage("a", -3), Stage("b", -2), Stage("c", -1), Stage("production", 0));
        (b.PromotesFrom, c.PromotesFrom, production.PromotesFrom) = ([a.Id], [b.Id], [c.Id]);
        return [a, b, c, production, Stage("hr", 0, Hr),
            new() { Id = Guid.NewGuid(), TenantId = Tenant, Name = "fix", Purpose = EnvironmentPurpose.Feature, ForkedFrom = b.Id, Order = -2 }];
    }

    private static string Route(List<TenantEnvironment> all, string order)
    {
        string Name(Guid id) => all.Single(e => e.Id == id).Name;
        var routes = EnvironmentLanes.Reorder(all, Tenant, [.. order.Split(',').Select(n => all.Single(e => e.Name == n).Id)]);
        return string.Join(' ', routes.Select(r => $"{r.Stage.Name}<{string.Join(',', r.PromotesFrom.Select(Name))}"));
    }
}
