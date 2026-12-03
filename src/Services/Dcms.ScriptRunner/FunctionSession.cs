using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dcms.Functions.Sandbox;
using Microsoft.Extensions.Options;

namespace Dcms.ScriptRunner;

/// <summary>
/// Runs one function for one caller over one WebSocket (ADR 0029). The caller sends
/// <c>{"type":"start","sandbox","mode":"run"|"describe","bundle",…,"input","context","limits"}</c>, answers each
/// <c>{"type":"call"}</c> it is sent with <c>{"type":"reply"}</c>, receives the function's
/// <c>{"type":"log"}</c> lines as they happen, and finally one <c>{"type":"done","status":"ok"|"error"|"limit"}</c>.
///
/// <para>The function runs in its tenant environment's sandbox (SR4, ADR 0041), whose agent this
/// connects to and relays: this host holds no credentials and reaches nothing, so what a call may
/// do is decided by the caller's broker, never here. What is decided here is how much a run may
/// take: wall time, host calls, bytes moved through them, log and result size. Past any of them
/// the connection to the sandbox is closed, which ends the run there, and the run ends as
/// <c>limit</c>. The sandbox decides only its own memory.</para>
/// </summary>
public sealed partial class FunctionSession(IOptions<ScriptRunnerOptions> options, ISandboxes sandboxes, ILogger<FunctionSession> logger)
{
    /// <summary>A tenant environment: <c>{tenant:N}-{environment:N}</c>.</summary>
    [GeneratedRegex("^[0-9a-f]{32}-[0-9a-f]{32}$")]
    public static partial Regex SandboxKey();

    [GeneratedRegex("^[0-9a-f]{32,64}$")]
    private static partial Regex CodeHash();

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ScriptRunnerOptions _o = options.Value;

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        var start = await ReceiveAsync(socket, ct, _o.MaxStartBytes);
        var relay = new Relay();
        var done = start.Message is { } message
            ? await RunAsync(socket, message, relay, ct)
            : Done("error", error: start.Oversized ? "The start message is too large." : "The session must begin with a start message.");
        if (socket.State == WebSocketState.Open)
        {
            await SendAsync(socket, done, ct);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
        // The reply relay is never cancelled — a cancelled receive aborts the socket, and the done
        // above could not be sent — so it ends when the caller closes its side, or soon after.
        try
        {
            await relay.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            // The request ends; Kestrel aborts the socket and the receive with it.
        }
    }

    private sealed class Relay
    {
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private async Task<JsonObject> RunAsync(WebSocket socket, JsonObject start, Relay relay, CancellationToken ct)
    {
        // deno-ts: an esbuild bundle (ADR 0029). dotnet: a compiled assembly and the class to run (ADR 0030).
        var dotnet = Text(start["runtime"]) == "dotnet";
        // The code given in the start, as the sandbox takes it (CodeParts): tests and one-off runs.
        byte[]? code;
        try
        {
            code = CodeParts.FromJson(start);
        }
        catch (FormatException)
        {
            return Done("error", error: "The function's code is not valid base64.");
        }
        // A caller that names its code by hash sends it only when the sandbox asks (ADR 0041): a
        // warm run of a deployment carries no code at all.
        var namedHash = Text(start["codeHash"]) is { } h && CodeHash().IsMatch(h) ? h : null;
        if (Text(start["type"]) != "start" || (code is null && namedHash is null) || (dotnet && Text(start["class"]) is null))
        {
            return Done("error", error: "The session must begin with a start message.");
        }
        if (Text(start["sandbox"]) is not { } key || !SandboxKey().IsMatch(key))
        {
            return Done("error", error: "The session must name its tenant environment's sandbox.");
        }
        if ((code?.Length ?? 0) > _o.MaxBundleChars)
        {
            return Done("limit", error: $"A function's code is at most {_o.MaxBundleChars:N0} bytes.");
        }
        var limits = start["limits"] as JsonObject;
        var size = start["sandboxSize"] is JsonObject s
            ? new SandboxSize(Clamp(s["memoryMb"], 256, 65_536, 768), Clamp(s["cpus"], 1, 64, 2))
            : null;
        var timeout = TimeSpan.FromMilliseconds(Clamp(limits?["timeoutMs"], 100, _o.MaxSessionTimeoutMs, 30_000));
        var heap = Clamp(limits?["heapMb"], 32, _o.MaxSessionHeapMegabytes, _o.DefaultSessionHeapMegabytes);

        // Sent once per sandbox, when it says it has not got it.
        var hash = code is null ? namedHash! : Convert.ToHexStringLower(SHA256.HashData(code))[..32];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var (connection, lines, refused) = await OpenAsync(key, size, deadline.Token, ct);
        if (connection is null || lines is null)
        {
            return Done("error", error: refused);
        }
        await using var _ = connection;
        var agent = new AgentLink(connection);
        var run = new Budget(agent);
        try
        {
            await agent.WriteAsync(new JsonObject
            {
                ["type"] = "start",
                ["runtime"] = dotnet ? "dotnet" : "deno-ts",
                ["mode"] = Text(start["mode"]) is "describe" or "load" ? Text(start["mode"]) : "run",
                ["class"] = Text(start["class"]),
                ["input"] = start["input"]?.DeepClone(),
                ["context"] = start["context"]?.DeepClone(),
                ["heapMb"] = heap,
                // A deployed function's process is kept for its next run (#607): the caller names the deployment.
                ["warm"] = Text(start["warm"]),
                // How long that process stays after this run: its app instance's "keep warm" (the agent clamps it).
                ["keepSeconds"] = start["keepSeconds"] is JsonValue keep && keep.TryGetValue<int>(out var seconds) ? seconds : null,
                ["codeHash"] = hash,
            }.ToJsonString(), deadline.Token);

            relay.Task = RelayRepliesAsync(socket, agent, run, ct);
            var done = await RelayCallsAsync(socket, lines, agent, code, run, deadline.Token);
            if (run.Failure is { } failure)
            {
                return failure;
            }
            if (done is not null)
            {
                run.Finished = true;
                return done;
            }
            return Done("error", error: "The function's sandbox ended the run without an answer.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            agent.Close();
            return run.Failure ?? Done("limit", error: $"The function ran longer than {timeout.TotalSeconds:0.#} s.");
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            return run.Failure ?? Done("error", error: "The function's sandbox went away during the run.");
        }
    }

    /// <summary>
    /// Connects to the tenant environment's agent and checks it is that sandbox's. The socket is in a
    /// directory the sandbox's own code can write, so it could point it at another sandbox's: an
    /// agent that is not this tenant environment's gets nothing.
    /// </summary>
    private async Task<(Stream? Connection, LineReader? Lines, string? Refused)> OpenAsync(string key, SandboxSize? size, CancellationToken deadline, CancellationToken ct)
    {
        Stream connection;
        try
        {
            connection = await sandboxes.ConnectAsync(key, size, deadline);
        }
        catch (Exception e) when (e is SocketException or IOException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "The function sandbox {Sandbox} could not be reached.", key);
            return (null, null, "The function's sandbox could not be started. Try again in a moment.");
        }
        try
        {
            var lines = new LineReader(connection, _o.MaxMessageBytes);
            if (Parse(await lines.ReadAsync(deadline) ?? "") is { } hello && Text(hello["type"]) == "hello" && Text(hello["sandbox"]) == key)
            {
                return (connection, lines, null);
            }
            logger.LogWarning("The socket of sandbox {Sandbox} answered as another sandbox; the run was refused.", key);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "The function sandbox {Sandbox} did not say who it is.", key);
        }
        await connection.DisposeAsync();
        return (null, null, "The function's sandbox could not be reached. Try again in a moment.");
    }

    /// <summary>
    /// The build's describe pass (ADR 0041): imports a TypeScript bundle in its tenant environment's
    /// sandbox, as a run would, and returns what <c>defineFunction</c> was given. Code outside the
    /// handler runs here, so it runs where the tenant's runs do, never in script-runner.
    /// </summary>
    public async Task<(JsonNode? Definition, string? Error)> DescribeAsync(string key, string bundle, TimeSpan timeout, CancellationToken ct)
    {
        if (!SandboxKey().IsMatch(key))
        {
            return (null, "The build must name its tenant environment's sandbox.");
        }
        var code = CodeParts.FromJson(new JsonObject { ["bundle"] = bundle })!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(code))[..32];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var (connection, lines, refused) = await OpenAsync(key, null, deadline.Token, ct);
        if (connection is null || lines is null)
        {
            return (null, refused);
        }
        await using var _ = connection;
        var agent = new AgentLink(connection);
        try
        {
            await agent.WriteAsync(new JsonObject
            {
                ["type"] = "start", ["runtime"] = "deno-ts", ["mode"] = "describe",
                ["heapMb"] = _o.DefaultSessionHeapMegabytes, ["codeHash"] = hash,
            }.ToJsonString(), deadline.Token);
            while (await lines.ReadAsync(deadline.Token) is { } line)
            {
                if (Parse(line) is not { } message)
                {
                    continue;
                }
                switch (Text(message["type"]))
                {
                    case "need":
                        await agent.WriteAsync(code, deadline.Token);
                        break;
                    case "call":
                        return (null, "Code outside the function's handler runs when it is loaded, and may not call the SDK.");
                    case "done" when message["ok"]?.GetValueKind() == JsonValueKind.True:
                        return message["result"]?.ToJsonString().Length > _o.MaxResultChars
                            ? (null, "The function's definition is too large.")
                            : (message["result"]?.DeepClone(), null);
                    case "done":
                        return (null, Text(message["error"]) ?? "The function could not be loaded.");
                }
            }
            return (null, "The function could not be loaded.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"Loading the function took longer than {timeout.TotalSeconds:0} s. Code outside its handler runs at load time and may not call the SDK.");
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            return (null, "The function's sandbox went away while loading it.");
        }
    }

    /// <summary>The sandbox to the caller: host calls and log lines, until the function's done line or the end of the connection.</summary>
    private async Task<JsonObject?> RelayCallsAsync(WebSocket socket, LineReader lines, AgentLink agent, byte[]? code, Budget run, CancellationToken ct)
    {
        // The agent asks for code once, before anything of the run: a later need is the function
        // writing to its own stdout, and would have megabytes of code sent again for each line.
        var first = true;
        while (await lines.ReadAsync(ct) is { } line)
        {
            if (line.Length > _o.MaxMessageBytes)
            {
                return run.Fail($"A host call is at most {_o.MaxMessageBytes:N0} bytes.");
            }
            if (Parse(line) is not { } message)
            {
                // Whatever the function wrote to stdout itself; the protocol's lines are JSON.
                continue;
            }
            var type = Text(message["type"]);
            if (type == "need" && !first)
            {
                return run.Fail("The function wrote the sandbox's own messages to its output.");
            }
            first = false;
            switch (type)
            {
                case "need" when code is not null:
                    await agent.WriteAsync(code, ct);
                    break;

                case "need":
                    // The caller named its code by hash: it sends the code, relayed below.
                    await SendAsync(socket, new JsonObject { ["type"] = "need" }, ct);
                    break;

                case "call":
                    if (++run.Calls > _o.MaxCalls)
                    {
                        return run.Fail($"A function makes at most {_o.MaxCalls:N0} host calls.");
                    }
                    if ((run.IoBytes += line.Length) > _o.MaxIoBytes)
                    {
                        return run.Fail($"A function moves at most {_o.MaxIoBytes / (1024 * 1024)} MB through host calls.");
                    }
                    await SendAsync(socket, new JsonObject
                    {
                        ["type"] = "call",
                        ["id"] = message["id"]?.DeepClone(),
                        ["op"] = Text(message["op"]),
                        ["args"] = message["args"]?.DeepClone(),
                    }, ct);
                    break;

                case "log" when !run.LogCut:
                    var text = Text(message["message"]) ?? "";
                    var room = _o.MaxLogChars - run.LogChars;
                    // The first line that does not fit says the log was cut, then nothing more is sent.
                    var truncated = text.Length > room;
                    run.LogCut = truncated;
                    run.LogChars += Math.Min(text.Length, room);
                    await SendAsync(socket, new JsonObject
                    {
                        ["type"] = "log",
                        ["level"] = Text(message["level"]) is "info" or "debug" or "warn" or "error" ? Text(message["level"]) : "log",
                        ["message"] = truncated ? text[..room] + $" … (the log is cut at {_o.MaxLogChars:N0} characters)" : text,
                    }, ct);
                    break;

                case "done":
                    if (message["ok"]?.GetValueKind() != JsonValueKind.True)
                    {
                        // Running out of memory is reported by the runtime, or by the agent for a process that died of it.
                        return Done(message["limit"]?.GetValueKind() == JsonValueKind.True ? "limit" : "error",
                            error: Text(message["error"]) ?? "The function failed.");
                    }
                    var result = message["result"]?.DeepClone();
                    if ((result?.ToJsonString().Length ?? 0) > _o.MaxResultChars)
                    {
                        return run.Fail($"A function's result is at most {_o.MaxResultChars:N0} characters.");
                    }
                    return Done("ok", result);
            }
        }
        return null;
    }

    /// <summary>
    /// The caller to the sandbox: replies to host calls, until the caller closes. A caller that goes
    /// away mid-run ends the run. <paramref name="ct"/> is the request's: see <see cref="Relay"/>.
    /// </summary>
    private async Task RelayRepliesAsync(WebSocket socket, AgentLink agent, Budget run, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // As large as a start: the code the sandbox asked for comes this way.
                var received = await ReceiveAsync(socket, ct, _o.MaxStartBytes);
                if (received.Oversized)
                {
                    run.Fail($"A host call's reply is at most {_o.MaxMessageBytes:N0} bytes.");
                    return;
                }
                if (received.Code is { } code)
                {
                    // Not the function's I/O: what the sandbox caches under the start's codeHash, passed on as it came.
                    if (!CodeParts.Valid(code))
                    {
                        run.Fail("The function's code was not sent whole.");
                        return;
                    }
                    await agent.WriteAsync(code, ct);
                    continue;
                }
                if (received.Message is not { } reply)
                {
                    // A caller gone mid-run ends the run; one that closes after the answer leaves a
                    // kept process to its next run.
                    if (!run.Finished) agent.Close();
                    return;
                }
                if (Text(reply["type"]) == "code")
                {
                    // In JSON, from a caller not yet sending it as bytes (a deploy rolling them one by one).
                    await agent.WriteAsync(CodeParts.FromJson(reply) ?? [], ct);
                    continue;
                }
                if (Text(reply["type"]) != "reply")
                {
                    continue;
                }
                var line = new JsonObject
                {
                    ["type"] = "reply",
                    ["id"] = reply["id"]?.DeepClone(),
                    ["ok"] = reply["ok"]?.GetValueKind() == JsonValueKind.True,
                    ["result"] = reply["result"]?.DeepClone(),
                    ["error"] = Text(reply["error"]),
                }.ToJsonString();
                if (line.Length > _o.MaxMessageBytes)
                {
                    run.Fail($"A host call's reply is at most {_o.MaxMessageBytes:N0} bytes.");
                    return;
                }
                if ((run.IoBytes += line.Length) > _o.MaxIoBytes)
                {
                    run.Fail($"A function moves at most {_o.MaxIoBytes / (1024 * 1024)} MB through host calls.");
                    return;
                }
                await agent.WriteAsync(line, ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException or SocketException
                                       or ObjectDisposedException or InvalidOperationException)
        {
            // The run is over, the sandbox gone, or the caller: each ends the relay, nothing to report from here.
        }
    }

    /// <summary>The connection to the sandbox's agent: lines out, one writer at a time; closing it ends the run there.</summary>
    private sealed class AgentLink(Stream connection)
    {
        private readonly SemaphoreSlim _write = new(1);

        /// <summary>Bytes as they are: a code message carries its own header line.</summary>
        public async Task WriteAsync(byte[] bytes, CancellationToken ct)
        {
            await _write.WaitAsync(ct);
            try
            {
                await connection.WriteAsync(bytes, ct);
                await connection.FlushAsync(ct);
            }
            finally
            {
                _write.Release();
            }
        }

        public async Task WriteAsync(string line, CancellationToken ct)
        {
            await _write.WaitAsync(ct);
            try
            {
                await connection.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct);
                await connection.FlushAsync(ct);
            }
            finally
            {
                _write.Release();
            }
        }

        public void Close() => connection.Dispose();
    }

    private static Task SendAsync(WebSocket socket, JsonObject message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, endOfMessage: true, ct);

    /// <summary>A JSON message, or a binary one (a deployment's code, <see cref="CodeParts"/>).</summary>
    private readonly record struct Received(JsonObject? Message, bool Oversized = false, byte[]? Code = null);

    private async Task<Received> ReceiveAsync(WebSocket socket, CancellationToken ct, long? max = null)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await socket.ReceiveAsync(chunk, ct);
            if (read.MessageType == WebSocketMessageType.Close)
            {
                return new Received(null);
            }
            if (buffer.Length + read.Count > (max ?? _o.MaxMessageBytes))
            {
                return new Received(null, Oversized: true);
            }
            buffer.Write(chunk, 0, read.Count);
            if (read.EndOfMessage)
            {
                return read.MessageType == WebSocketMessageType.Binary
                    ? new Received(null, Code: buffer.ToArray())
                    : new Received(Parse(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)));
            }
        }
    }

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int Clamp(JsonNode? node, int min, int max, int fallback) =>
        Math.Clamp(node is JsonValue value && value.TryGetValue<int>(out var n) ? n : fallback, min, max);

    private static JsonObject Done(string status, JsonNode? result = null, string? error = null) =>
        new() { ["type"] = "done", ["status"] = status, ["result"] = result, ["error"] = error };

    /// <summary>What one run has used so far, and the first limit it broke.</summary>
    private sealed class Budget(AgentLink agent)
    {
        public int Calls;
        public long IoBytes;
        public volatile bool Finished;
        public int LogChars;
        public bool LogCut;
        public JsonObject? Failure { get; private set; }

        public JsonObject Fail(string message)
        {
            Failure ??= Done("limit", error: message);
            agent.Close();
            return Failure;
        }
    }
}
