extern alias ScriptRunnerApp;

using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dcms.Functions.Sandbox;
using Microsoft.Extensions.Logging.Abstractions;
using ScriptRunnerApp::Dcms.ScriptRunner;

namespace Dcms.IntegrationTests.Functions;

/// <summary>
/// A sandbox keeps one C# process started ahead for a cold run (ADR 0041). It holds a process slot
/// like any other, so it must give that slot up to a run that needs one, or the run waits for good.
/// </summary>
public sealed class SpareProcessTests(DenoBinary deno) : IClassFixture<DenoBinary>
{
    private sealed class OneAgent(string socket) : ISandboxes
    {
        public async Task<Stream> ConnectAsync(string key, SandboxSize? size, CancellationToken ct)
        {
            var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
            return new NetworkStream(client, ownsSocket: true);
        }
    }

    [Fact]
    public async Task A_spare_process_gives_its_slot_to_a_run_that_needs_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new ScriptRunnerOptions { DenoPath = deno.Path };
        var directory = Directory.CreateTempSubdirectory("dcms-spare-");
        var socket = Path.Combine(directory.FullName, "agent.sock");
        using var stop = new CancellationTokenSource();
        using var agent = new Agent(new AgentOptions
        {
            DenoPath = options.DenoPath,
            SessionHarnessPath = options.SessionHarnessPath,
            DotnetPath = options.DotnetPath,
            WorkerPath = options.WorkerPath,
            MaxSessions = 1,
            Spare = true,
            SandboxKey = SessionDriver.TestSandbox,
        });
        var listening = agent.ListenAsync(socket, stop.Token);
        SpinWait.SpinUntil(() => File.Exists(socket), TimeSpan.FromSeconds(5));
        await Task.Delay(500, ct); // the spare takes the only slot
        var session = new FunctionSession(Microsoft.Extensions.Options.Options.Create(options), new OneAgent(socket),
            NullLogger<FunctionSession>.Instance);

        // TypeScript cannot use the C# spare: it needs the slot the spare holds.
        var run = await SessionDriver.RunAsync(session, new JsonObject
        {
            ["type"] = "start",
            ["bundle"] = "export default 1;",
            ["input"] = null,
            ["context"] = new JsonObject(),
            ["limits"] = new JsonObject { ["timeoutMs"] = 10_000 },
        }).WaitAsync(TimeSpan.FromSeconds(30), ct);

        run.Done["error"]!.GetValue<string>().Should().Contain("export default defineFunction", "it ran, in Deno");
        await stop.CancelAsync();
        await listening.ContinueWith(_ => { }, TaskScheduler.Default);
        directory.Delete(recursive: true);
    }

    [Fact]
    public async Task A_sandbox_stays_while_an_app_instance_keeps_warm()
    {
        // "Keep warm" (keepSeconds): the sandbox outlives its own idle time while a deployment asks for it.
        var ct = TestContext.Current.CancellationToken;
        var options = new ScriptRunnerOptions { DenoPath = deno.Path };
        var directory = Directory.CreateTempSubdirectory("dcms-keep-");
        var socket = Path.Combine(directory.FullName, "agent.sock");
        using var stop = new CancellationTokenSource();
        using var agent = new Agent(new AgentOptions
        {
            DenoPath = options.DenoPath, SessionHarnessPath = options.SessionHarnessPath,
            DotnetPath = options.DotnetPath, WorkerPath = options.WorkerPath, SandboxKey = SessionDriver.TestSandbox,
            WarmIdleSeconds = 1,
        });
        var listening = agent.ListenAsync(socket, stop.Token);
        SpinWait.SpinUntil(() => File.Exists(socket), TimeSpan.FromSeconds(5));
        var session = new FunctionSession(Microsoft.Extensions.Options.Options.Create(options), new OneAgent(socket),
            NullLogger<FunctionSession>.Instance);
        Task<SessionRun> Run(string owner, int? keepSeconds) => SessionDriver.RunAsync(session, new JsonObject
        {
            ["type"] = "start", ["bundle"] = "export default 1;", ["warm"] = owner, ["keepSeconds"] = keepSeconds,
            ["input"] = null, ["context"] = new JsonObject(), ["limits"] = new JsonObject { ["timeoutMs"] = 10_000 },
        }).WaitAsync(TimeSpan.FromSeconds(30), ct);

        await Run("t:default", null);
        await Task.Delay(1500, ct);
        agent.Expired(TimeSpan.Zero).Should().BeTrue("without the setting a deployment is kept the sandbox's own idle time, 1 s here");

        await Run("t:kept", 3600);
        await Task.Delay(1500, ct);
        agent.Expired(TimeSpan.Zero).Should().BeFalse("the instance keeps warm for an hour");
        await stop.CancelAsync();
        await listening.ContinueWith(_ => { }, TaskScheduler.Default);
        directory.Delete(recursive: true);
    }
}
