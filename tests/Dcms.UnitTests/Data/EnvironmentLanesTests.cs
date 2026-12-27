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
    public void The_order_is_the_pipeline_whatever_routes_were_set_by_hand()
    {
        // As found on dev: production takes from the front stage and b from production.
        var all = Pipeline();
        TenantEnvironment Of(string name) => all.Single(e => e.Name == name);
        (Of("production").PromotesFrom, Of("b").PromotesFrom, Of("c").PromotesFrom) = ([Of("a").Id, Of("c").Id], [Of("production").Id], []);
        Route(all, "a,c,b,production").Should().Be("a< c<a b<c production<b");
        // Temporary environments still merge back into the stage they branched from.
        Of("b").PromotesFrom = [Of("a").Id, Of("fix").Id];
        Route(all, "b,a,c,production").Should().Be("b<fix a<b c<a production<c");
        EnvironmentLanes.Reorder(all, Tenant, [.. EnvironmentLanes.StagesOf(all, Tenant).Select(e => e.Id)])
            .Select(r => r.Order).Should().Equal(-3, -2, -1, 0);
    }

    [Fact]
    public void What_deploys_by_itself_follows_the_order()
    {
        var all = Pipeline();
        TenantEnvironment Of(string name) => all.Single(e => e.Name == name);
        (Of("b").AutoDeployFrom, Of("c").AutoDeployFrom, Of("production").AutoDeployFrom) = ("a", "b, feature/*", "release/*");
        string?[] Auto(params string[] order) =>
            [.. EnvironmentLanes.Reorder(all, Tenant, [.. order.Select(n => Of(n).Id)]).Select(r => r.AutoDeployFrom)];
        Auto("a", "b", "c", "production").Should().Equal(null, "a", "b, feature/*", "release/*");
        Auto("b", "a", "c", "production").Should().Equal(null, null, "a, feature/*", "release/*");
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
