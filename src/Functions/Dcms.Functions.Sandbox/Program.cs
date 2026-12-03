using Dcms.Functions.Sandbox;

// A tenant environment's function sandbox (ADR 0041): its agent, until nothing has run for
// DCMS_IDLE_SECONDS; then it exits and the container goes (--rm). The next run starts another.
// Everything else comes from the image.
var options = new AgentOptions
{
    DenoPath = "deno",
    SessionHarnessPath = "/opt/dcms/session-harness.js",
    DotnetPath = "dotnet",
    WorkerPath = "/opt/dcms/worker/Dcms.Functions.Worker.dll",
    EgressDirectory = "/tmp/egress",
    // Which sandbox this is, as sandbox-runner started it: what script-runner checks on connecting.
    SandboxKey = Environment.GetEnvironmentVariable("DCMS_SANDBOX_KEY") is { Length: > 0 } key
        ? key : throw new InvalidOperationException("DCMS_SANDBOX_KEY is not set."),
};
if (int.TryParse(Environment.GetEnvironmentVariable("DCMS_MAX_SESSIONS"), out var sessions)) options.MaxSessions = sessions;
var idle = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("DCMS_IDLE_SECONDS"), out var s) ? s : 900);
// A deployment's last warm process lives as long as the sandbox, and a C# process waits ready for a cold run.
options.KeepLastSeconds = (int)idle.TotalSeconds;
options.Spare = true;

using var agent = new Agent(options);
using var stop = new CancellationTokenSource();
_ = Task.Run(async () =>
{
    while (!agent.Expired(idle)) await Task.Delay(TimeSpan.FromSeconds(15));
    await stop.CancelAsync();
});
try
{
    await agent.ListenAsync(args is [var socket] ? socket : "/run/dcms/agent.sock", stop.Token);
}
catch (OperationCanceledException)
{
    // Idle: the sandbox ends here.
}
