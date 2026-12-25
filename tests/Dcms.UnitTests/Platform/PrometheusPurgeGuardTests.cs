using Dcms.PlatformApi.Observability;

namespace Dcms.UnitTests.Platform;

/// <summary>Prometheus deletes whatever a matcher selects, at once and for good: this check is all that stands before it.</summary>
public class PrometheusPurgeGuardTests
{
    [Theory]
    [InlineData("up")]
    [InlineData("up{}")]
    [InlineData("http_requests_total{job=~\".*\"}")]
    [InlineData("{job=\"edge\"}")]
    [InlineData(" { instance != \"a\" , job = 'edge', } ")]
    [InlineData("{__name__=\"up\"}")]
    [InlineData("{path=\"/a,b{c}\\\"d\"}")]
    public void A_metric_or_an_exact_label_is_enough(string matcher) =>
        PrometheusClient.NamesItsSeries(matcher).Should().BeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{__name__=~\".+\"}")]
    [InlineData("{__name__!=\"\"}")]
    [InlineData("{job=~\".*\"}")]
    [InlineData("{job=~\".+\", instance=~\".*\"}")]
    [InlineData("{job!=\"no-such-job\"}")]
    [InlineData("{no_such_label=\"\"}")]
    [InlineData("{no_such_label =  ''}")]
    [InlineData("{job=~'.*|a=\"b\"'}")]
    [InlineData("{job=~\".*|\\\",a=\\\"b\"}")]
    [InlineData("up or {job=~\".*\"}")]
    [InlineData("{job=\"edge\"} # }")]
    public void Anything_that_could_select_every_series_is_refused(string matcher) =>
        PrometheusClient.NamesItsSeries(matcher).Should().BeFalse();
}
