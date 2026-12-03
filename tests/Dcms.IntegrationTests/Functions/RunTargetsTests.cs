using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.Functions.Build;
using Dcms.Plugins.Functions.Runtime;
using Dcms.Shared.Data.Functions;

namespace Dcms.IntegrationTests.Functions;

/// <summary>
/// A built deployment is parsed once, not per call: hr-system's 143-function C# deployment (3.5 MB
/// of bundles) was parsed by every call of a page at once and ran admin-api out of memory.
/// </summary>
public sealed class RunTargetsTests
{
    private static FunctionDeployment Deployment(int number)
    {
        var (specs, problems) = FunctionManifest.Read(new Dictionary<string, JsonNode?>
        {
            ["orders/total"] = new JsonObject(),
            ["orders/list"] = new JsonObject(),
        });
        problems.Should().BeEmpty();
        return new FunctionDeployment
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            InstanceId = Guid.NewGuid(),
            Number = number,
            Manifest = FunctionManifest.Serialize(specs),
            Bundles = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["orders/total"] = "export default () => 1;",
                ["orders/list"] = "export default () => [];",
            }),
        };
    }

    [Fact]
    public void A_built_deployment_is_parsed_once_and_its_functions_share_it()
    {
        var deployment = Deployment(number: 7);

        var total = RunTargets.Of(deployment, "orders/total", [])!;
        var list = RunTargets.Of(deployment, "orders/list", [])!;

        total.Bundle.Should().Be("export default () => 1;");
        list.Artifacts.Should().BeSameAs(total.Artifacts);
        // A function it invokes is found in what the run already holds.
        RunTargets.Of(total.Deployment, total.Artifacts, "orders/list", []).Should().NotBeNull();
        RunTargets.Of(deployment, "orders/missing", []).Should().BeNull();
    }

    [Fact]
    public void A_runs_code_is_built_once_as_a_header_line_and_its_raw_bytes()
    {
        var deployment = Deployment(number: 8);
        var target = RunTargets.Of(deployment, "orders/total", [])! with { Bundle = "a+b/c=" };

        var code = target.Artifacts.Code(target);
        var newline = Array.IndexOf(code, (byte)'\n');
        var header = JsonNode.Parse(code.AsSpan(0, newline))!;

        header["type"]!.GetValue<string>().Should().Be("code");
        header["parts"]!["bundle"]!.GetValue<int>().Should().Be(6);
        System.Text.Encoding.UTF8.GetString(code, newline + 1, code.Length - newline - 1).Should().Be("a+b/c=");
        Dcms.Functions.Sandbox.CodeParts.Valid(code).Should().BeTrue("script-runner passes on only a whole message");
        target.Artifacts.Code(target).Should().BeSameAs(code);
    }

    [Fact]
    public void A_draft_is_parsed_for_its_one_test_and_not_kept()
    {
        var draft = Deployment(number: 0);

        RunTargets.Of(draft, "orders/total", [])!.Artifacts
            .Should().NotBeSameAs(RunTargets.Of(draft, "orders/total", [])!.Artifacts);
    }
}
