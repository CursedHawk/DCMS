using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.Sockets;
using Dcms.Functions.Sandbox;
using Microsoft.Extensions.Options;

namespace Dcms.ScriptRunner;

/// <summary>Where a tenant environment's functions run (ADR 0041): a connection to its sandbox's agent, one per run.</summary>
public interface ISandboxes
{
    /// <param name="key"><c>{tenant:N}-{environment:N}</c>, checked by the caller.</param>
    Task<Stream> ConnectAsync(string key, CancellationToken ct);
}

/// <summary>
/// The sandboxes sandbox-runner keeps, one gVisor container per tenant environment. Their agents'
/// sockets are on a volume this service shares, <c>{SandboxSocketRoot}/{key}/agent.sock</c>; a
/// sandbox stopped for being idle is started again by asking for it.
/// </summary>
public sealed class SandboxRunnerSandboxes(HttpClient http, IOptions<ScriptRunnerOptions> options) : ISandboxes
{
    public const string HttpClientName = "sandbox-runner";

    public async Task<Stream> ConnectAsync(string key, CancellationToken ct)
    {
        var socket = Path.Combine(options.Value.SandboxSocketRoot, key, "agent.sock");
        try
        {
            return await ConnectUnixAsync(socket, ct);
        }
        catch (SocketException)
        {
            // Not running (never started, or stopped while idle): started, then reached. Its socket
            // directory is made here, where the whole volume is, and is all the sandbox mounts.
            Directory.CreateDirectory(Path.GetDirectoryName(socket)!);
            using var response = await http.PutAsync($"/function-sandboxes/{key}", null, ct);
            response.EnsureSuccessStatusCode();
            // Its agent binds the socket a moment after the container starts.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await ConnectUnixAsync(socket, ct);
                }
                catch (SocketException) when (attempt < 150)
                {
                    await Task.Delay(100, ct);
                }
            }
        }
    }

    internal static async Task<Stream> ConnectUnixAsync(string path, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>
/// The same agent, in this process: where there is no sandbox-runner (the integration tests, a dev
/// box). Every run is still a process of its own under <see cref="Confined"/>, as before SR4; only
/// the sandbox around them is missing.
/// </summary>
public sealed class LocalSandboxes(IOptions<ScriptRunnerOptions> options, ILogger<LocalSandboxes> logger) : ISandboxes, IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<(Agent Agent, string Socket)>> _agents = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("dcms-sandboxes-");

    public Task<Stream> ConnectAsync(string key, CancellationToken ct) =>
        SandboxRunnerSandboxes.ConnectUnixAsync(_agents.GetOrAdd(key, k => new(() => Start(k))).Value.Socket, ct);

    private (Agent, string) Start(string key)
    {
        var o = options.Value;
        var agent = new Agent(new AgentOptions
        {
            DenoPath = o.DenoPath,
            SessionHarnessPath = o.SessionHarnessPath,
            DotnetPath = o.DotnetPath,
            WorkerPath = o.WorkerPath,
            DataLimitMegabytes = o.DataLimitMegabytes,
            MaxSessions = o.MaxSessions,
            MaxWarmRuns = o.MaxWarmRuns,
            WarmIdleSeconds = o.WarmIdleSeconds,
            MaxMessageBytes = o.MaxMessageBytes,
            MaxStartBytes = o.MaxStartBytes,
            SandboxKey = key,
        }, message => logger.LogWarning("{Sandbox}: {Message}", key, message));
        var socket = Path.Combine(_root.FullName, $"{key}.sock");
        var listening = agent.ListenAsync(socket, _stop.Token);
        // Bound and listening before the first connect, or the listener's failure.
        SpinWait.SpinUntil(() => File.Exists(socket) || listening.IsCompleted, TimeSpan.FromSeconds(5));
        if (listening.IsFaulted) listening.GetAwaiter().GetResult();
        return (agent, socket);
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var lazy in _agents.Values.Where(a => a.IsValueCreated)) lazy.Value.Agent.Dispose();
        _root.Delete(recursive: true);
    }
}
