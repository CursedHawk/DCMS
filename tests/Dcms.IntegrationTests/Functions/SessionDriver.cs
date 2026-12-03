extern alias ScriptRunnerApp;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ScriptRunnerApp::Dcms.ScriptRunner;

namespace Dcms.IntegrationTests.Functions;

/// <param name="Needs">How often the sandbox asked for the code: once at most, and never once it has it.</param>
internal sealed record SessionRun(JsonObject Done, List<string> Logs, int Needs = 0);

/// <summary>
/// Drives one script-runner session as admin-api's FunctionRunner does: sends the start message,
/// answers each host call with <c>broker</c>, collects the log lines and the done message.
/// </summary>
internal static class SessionDriver
{
    /// <summary>The tenant environment a test's runs go to, unless its start names another.</summary>
    public const string TestSandbox = "00000000000000000000000000000001-00000000000000000000000000000002";

    /// <summary>A session whose sandboxes are agents in this process (ADR 0041): the runs that share it share their kept processes.</summary>
    public static FunctionSession Session(ScriptRunnerOptions options)
    {
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        return new FunctionSession(wrapped, new LocalSandboxes(wrapped, NullLogger<LocalSandboxes>.Instance), NullLogger<FunctionSession>.Instance);
    }

    /// <summary>A builder whose describe pass imports into an agent in this process (ADR 0041).</summary>
    public static FunctionBuilder Builder(ScriptRunnerOptions options) =>
        new(Microsoft.Extensions.Options.Options.Create(options), Session(options), NullLogger<FunctionBuilder>.Instance);

    public static Task<SessionRun> RunAsync(ScriptRunnerOptions options, JsonObject start,
        Func<string, JsonNode?, (bool Ok, JsonNode? Result, string? Error)>? broker = null) =>
        RunAsync(Session(options), start, broker);

    /// <summary>One run on a given session: runs that share it may share a kept process.</summary>
    /// <param name="code">What to answer the sandbox's <c>need</c> with, for a start that names its code by hash:
    /// sent as FunctionRunner sends it, one binary message (<see cref="Dcms.Functions.Sandbox.CodeParts"/>).</param>
    /// <param name="codeAsJson">Sent as JSON instead, as callers did before (a deploy that rolls services one by one).</param>
    public static async Task<SessionRun> RunAsync(FunctionSession session, JsonObject start,
        Func<string, JsonNode?, (bool Ok, JsonNode? Result, string? Error)>? broker = null, JsonObject? code = null, bool codeAsJson = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, client) = await PairAsync();
        using (server)
        using (client)
        {
            start["sandbox"] ??= TestSandbox;
            var serving = session.RunAsync(server, ct);
            await Send(client, start, ct);

            var logs = new List<string>();
            var needs = 0;
            JsonObject? done = null;
            while (await Receive(client, ct) is { } message)
            {
                switch (message["type"]!.GetValue<string>())
                {
                    case "call":
                        var (ok, result, error) = (broker ?? ((_, _) => (false, null, "no broker")))(message["op"]!.GetValue<string>(), message["args"]);
                        await Send(client, new JsonObject
                        {
                            ["type"] = "reply", ["id"] = message["id"]!.DeepClone(), ["ok"] = ok, ["result"] = result, ["error"] = error,
                        }, ct);
                        break;
                    case "log":
                        logs.Add($"{message["level"]}: {message["message"]}");
                        break;
                    case "need":
                        needs++;
                        if (code is null) throw new InvalidOperationException("The sandbox asked for code the test did not give.");
                        if (codeAsJson) await Send(client, code, ct);
                        else await client.SendAsync(Dcms.Functions.Sandbox.CodeParts.FromJson(code)!, WebSocketMessageType.Binary, true, ct);
                        break;
                    case "done":
                        done = message;
                        break;
                }
            }
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
            await serving;
            return new SessionRun(done ?? throw new InvalidOperationException("No done message."), logs, needs);
        }
    }

    private static async Task<(WebSocket Server, WebSocket Client)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var accepted = await listener.AcceptTcpClientAsync();
            await connect;
            return (WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true }),
                    WebSocket.CreateFromStream(tcp.GetStream(), new WebSocketCreationOptions { IsServer = false }));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static Task Send(WebSocket socket, JsonObject message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonObject?> Receive(WebSocket socket, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk, ct);
            if (read.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            buffer.Write(chunk, 0, read.Count);
            if (read.EndOfMessage)
            {
                return JsonNode.Parse(buffer.ToArray())!.AsObject();
            }
        }
    }
}
