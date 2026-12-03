extern alias ScriptRunnerApp;

using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ScriptRunnerApp::Dcms.ScriptRunner;

namespace Dcms.IntegrationTests.Functions;

/// <summary>
/// A sandbox's socket is in a directory its own code can write (ADR 0041). Code in tenant A that
/// points A's socket at tenant B's would have A's runs land in B's sandbox, beside B's warm
/// processes: script-runner must refuse an agent that is not the sandbox it asked for.
/// </summary>
public sealed class SandboxIdentityTests
{
    private const string A = "0000000000000000000000000000000a-0000000000000000000000000000000a";
    private const string B = "0000000000000000000000000000000b-0000000000000000000000000000000b";

    /// <summary>Every connection for any tenant reaches B's agent: what a swapped socket would do.</summary>
    private sealed class Redirected(LocalSandboxes local) : ISandboxes
    {
        public Task<Stream> ConnectAsync(string key, SandboxSize? size, CancellationToken ct) => local.ConnectAsync(B, size, ct);
    }

    [Fact]
    public async Task A_run_is_refused_by_an_agent_of_another_tenant_environment()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new ScriptRunnerOptions());
        using var local = new LocalSandboxes(options, NullLogger<LocalSandboxes>.Instance);
        var session = new FunctionSession(options, new Redirected(local), NullLogger<FunctionSession>.Instance);

        var run = await SessionDriver.RunAsync(session, new JsonObject
        {
            ["type"] = "start",
            ["sandbox"] = A,
            ["bundle"] = "export default 1;",
            ["input"] = null,
            ["context"] = new JsonObject(),
            ["limits"] = new JsonObject(),
        });

        run.Done["status"]!.GetValue<string>().Should().Be("error");
        run.Done["error"]!.GetValue<string>().Should().Contain("could not be reached");
    }
}
