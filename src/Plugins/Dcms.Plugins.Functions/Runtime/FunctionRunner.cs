using Dcms.Shared.Data.Tenancy;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.Functions.Build;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Functions;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Functions.Runtime;

/// <summary>Opens a session on script-runner's <c>/session</c>; tests swap in their in-process server.</summary>
public delegate Task<WebSocket> FunctionSocketFactory(CancellationToken ct);

/// <summary>What started a run: <c>http</c>, <c>manual</c>, <c>invoke</c>, <c>job</c>, and later the event kinds.</summary>
/// <param name="Generation">How many runs deep in a chain of enqueued jobs this is: 0 for one nothing enqueued.</param>
/// <param name="Origin">The action this run's chain began with; a new one when nothing set it off.</param>
/// <param name="RunId">The queued run, when it is one: what its writes and messages name as their cause.</param>
/// <param name="TraceParent">The queued run's stored traceparent: its span's parent, there being no live one.</param>
public sealed record RunTrigger(string Kind, JsonNode? Detail = null, int Generation = 0, RunOrigin? Origin = null, Guid? RunId = null,
    string? TraceParent = null)
{
    public RunOrigin Chain { get; } = Origin ?? RunOrigin.New();

    /// <summary>Requests wait for their answer; everything else is background work.</summary>
    public int MaxTimeoutMs => Kind is "http" or "manual" or "invoke" ? 30_000 : 300_000;
}

/// <summary>One function of one deployment, with the permissions it runs under (definer's rights).</summary>
/// <param name="Bundle">deno-ts: its bundle. dotnet: its class, run from <paramref name="Assembly"/> (ADR 0030).</param>
/// <param name="Packages">C#: the deployment's NuGet assemblies (ADR 0031), base64, loaded before <paramref name="Assembly"/>.</param>
/// <param name="Artifacts">The whole deployment's parsed build, for the functions this one invokes.</param>
public sealed record RunTarget(FunctionDeployment Deployment, FunctionSpec Function, IReadOnlyCollection<string> Vouched, string Bundle,
    string? Assembly, string? Pdb, string? SourceMap, IReadOnlyList<string>? Packages, DeploymentArtifacts Artifacts);

/// <param name="Status"><c>ok</c>, <c>error</c> (the function threw or a call was refused) or <c>limit</c>.</param>
/// <param name="Trace">Its host calls in order (<see cref="RunTrace"/>): what the editor's Runs and Run tabs show.</param>
public sealed record RunOutcome(string Status, JsonNode? Result, string? Error, string Logs, int Calls, long DurationMs, JsonArray? Trace = null)
{
    public bool Succeeded => Status == "ok";
}

/// <summary>
/// Runs a function (ADR 0029): one session on script-runner, whose sandbox holds no credentials
/// and reaches nothing, and every host call it makes answered here by <see cref="HostCalls"/>, in
/// this process, inside the run's tenant and environment. Calls are answered one at a time, in
/// order: a run's calls share its scope and its budgets.
/// </summary>
public sealed class FunctionRunner(FunctionSocketFactory sockets, IServiceProvider services)
{
    /// <summary>The instance's keep-warm setting; read from the instance list cached per environment.</summary>
    private async Task<int?> KeepWarmSecondsAsync(RunTarget target, CancellationToken ct)
    {
        if (services.GetService<IPluginInstanceStore>() is not { } store) return null;
        var instances = await store.ListEnabledAsync(target.Deployment.TenantId, ct);
        return FunctionsPlugin.KeepWarmSeconds(instances.FirstOrDefault(i => i.InstanceId == target.Deployment.InstanceId));
    }

    /// <summary>The workspace's Functions limits (ADR 0042) a start message carries.</summary>
    private sealed record Limits(long TimeoutMs, int HeapMb, long KeepSeconds, JsonObject SandboxSize);

    private async Task<Limits> LimitsAsync(RunTarget target, CancellationToken ct)
    {
        var limits = services.GetRequiredService<ITenantLimits>();
        // Each has a default; the catalogue's maximum stands in should one ever be unlimited.
        async Task<long> Get(string key) => await limits.GetAsync(target.Deployment.TenantId, key, ct) ?? TenantLimits.Get(key).Max;
        return new Limits(
            await Get(TenantLimits.FunctionsTimeoutSeconds) * 1000,
            (int)Math.Min(await Get(TenantLimits.FunctionsMemoryMb), int.MaxValue),
            await Get(TenantLimits.FunctionsKeepWarmMinutes) * 60,
            new JsonObject
            {
                ["memoryMb"] = await Get(TenantLimits.FunctionsSandboxMemoryMb),
                ["cpus"] = await Get(TenantLimits.FunctionsSandboxCpus),
            });
    }

    public const int MaxLogChars = 64 * 1024;
    public const int MaxDepth = 5;
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    public async Task<RunOutcome> RunAsync(
        RunTarget target, JsonNode? input, RunTrigger trigger, CancellationToken ct,
        JsonObject? request = null, JsonObject? user = null, int depth = 0, RunBudget? budget = null, JsonObject? simulatedTrigger = null)
    {
        // The run's span: a child of the request, job or run that started it, or -- queued, with
        // nothing live -- of whatever queued it. Its host calls (queries, fetches) nest under it,
        // and the function is told its trace id (ctx.run.traceId).
        var queued = trigger.TraceParent is { } stored && ActivityContext.TryParse(stored, null, out var parent) ? parent : default;
        using var activity = DcmsActivitySource.StartLinked($"function {target.Function.Name}", queued, ActivityKind.Internal);
        activity?.SetTag("dcms.function.name", target.Function.Name);
        activity?.SetTag("dcms.function.trigger", trigger.Kind);
        activity?.SetTag("dcms.function.deployment", target.Deployment.Number);
        activity?.SetTag("dcms.function.depth", depth);
        if (trigger.RunId is { } runId) activity?.SetTag("dcms.function.run_id", runId);

        var outcome = await RunInSessionAsync(target, input, trigger, ct, request, user, depth, budget, simulatedTrigger);
        activity?.SetTag("dcms.function.status", outcome.Status);
        if (!outcome.Succeeded) activity?.SetStatus(ActivityStatusCode.Error, outcome.Status);
        return outcome;
    }

    private async Task<RunOutcome> RunInSessionAsync(
        RunTarget target, JsonNode? input, RunTrigger trigger, CancellationToken ct,
        JsonObject? request, JsonObject? user, int depth, RunBudget? budget, JsonObject? simulatedTrigger)
    {
        // Every call the run makes resolves in the deployment's own environment, however it was started.
        using var rls = RlsScope.Environment(target.Deployment.TenantId, target.Deployment.EnvironmentId);
        var clock = Stopwatch.StartNew();
        var tenant = await LimitsAsync(target, ct);
        var timeout = (int)Math.Min(Math.Min(target.Function.TimeoutMs ?? trigger.MaxTimeoutMs, trigger.MaxTimeoutMs), tenant.TimeoutMs);
        var calls = ActivatorUtilities.CreateInstance<HostCalls>(services, target, trigger, depth, budget ?? new RunBudget());
        var logs = new StringBuilder();
        var trace = new RunTrace();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The runner enforces the limit; this only stops waiting on one that never answers.
        deadline.CancelAfter(timeout + 15_000);
        try
        {
            using var socket = await sockets(deadline.Token);
            var start = new JsonObject
            {
                ["type"] = "start",
                ["mode"] = "run",
                // Every run of a tenant environment goes to its own sandbox (ADR 0041), drafts included.
                ["sandbox"] = $"{target.Deployment.TenantId:N}-{target.Deployment.EnvironmentId:N}",
                ["input"] = input?.DeepClone(),
                ["context"] = new JsonObject
                {
                    // What the function is told started it. A test from the editor may claim a row
                    // event or a message (workbench W2); the run itself stays what it is.
                    ["trigger"] = simulatedTrigger?.DeepClone() ?? new JsonObject { ["kind"] = trigger.Kind, ["detail"] = trigger.Detail?.DeepClone() },
                    ["run"] = new JsonObject
                    {
                        ["function"] = target.Function.Name, ["deployment"] = target.Deployment.Number, ["depth"] = depth,
                        ["traceId"] = Activity.Current?.TraceId.ToHexString(),
                    },
                    ["request"] = request?.DeepClone(),
                    ["user"] = user?.DeepClone(),
                },
                ["limits"] = new JsonObject { ["timeoutMs"] = timeout, ["heapMb"] = Math.Min(target.Function.HeapMb ?? 128, tenant.HeapMb) },
                ["sandboxSize"] = tenant.SandboxSize,
            };
            if (target.Function.Runtime == FunctionManifest.Dotnet)
            {
                // C# (ADR 0030): the deployment's one assembly, and which class of it this function is.
                // Its assembly, PDB and packages follow from target.Artifacts.Code.
                start["runtime"] = FunctionManifest.Dotnet;
                start["class"] = target.Bundle;
            }
            // A deployed build runs in a process kept for it (#607, ADR 0041), in either language:
            // only ever its own runs. A draft (number 0) is built for one test and never kept.
            if (target.Deployment.Number > 0)
            {
                start["warm"] = $"{target.Deployment.TenantId:N}:{target.Deployment.Id:N}";
                // How long its last kept process stays after this run: the app instance's "Keep warm".
                if (await KeepWarmSecondsAsync(target, deadline.Token) is { } keep) start["keepSeconds"] = Math.Min(keep, tenant.KeepSeconds);
            }
            // The code by hash only: a sandbox that has it runs at once, one that has not asks (need).
            var code = target.Artifacts.Code(target);
            start["codeHash"] = target.Artifacts.CodeHash(target);
            await SendAsync(socket, start, deadline.Token);
            var sentCode = false;

            while (true)
            {
                var message = await ReceiveAsync(socket, deadline.Token);
                switch (message?["type"]?.GetValue<string>())
                {
                    case "need" when !sentCode:
                        // Once: script-runner passes on only the sandbox's own first need.
                        sentCode = true;
                        await SendCodeAsync(socket, code, deadline.Token);
                        break;
                    case "need":
                        await CloseAsync(socket);
                        return new RunOutcome("error", null, "The function's sandbox asked for its code twice.", logs.ToString(), calls.Count, clock.ElapsedMilliseconds, trace.Entries);
                    case "call":
                        var op = message["op"]?.GetValue<string>() ?? "";
                        var started = Stopwatch.GetTimestamp();
                        var reply = await calls.AnswerAsync(op, message["args"], deadline.Token);
                        trace.Add(op, message["args"], reply, Stopwatch.GetElapsedTime(started));
                        reply["type"] = "reply";
                        reply["id"] = message["id"]?.DeepClone();
                        await SendAsync(socket, reply, deadline.Token);
                        break;
                    case "log":
                        Append(logs, message["level"]?.GetValue<string>() ?? "log", message["message"]?.GetValue<string>() ?? "");
                        break;
                    case "done":
                        await CloseAsync(socket);
                        // A TypeScript error's frames point into the bundle: name the repository's files.
                        var error = message["error"]?.GetValue<string>() is { } raw ? SourceMaps.Map(raw, target.SourceMap) : null;
                        return new RunOutcome(
                            message["status"]?.GetValue<string>() ?? "error", message["result"]?.DeepClone(),
                            error, logs.ToString(), calls.Count, clock.ElapsedMilliseconds, trace.Entries);
                    case null:
                        return new RunOutcome("error", null, "The function's session ended without an answer.", logs.ToString(), calls.Count, clock.ElapsedMilliseconds, trace.Entries);
                }
            }
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException
                                      || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new RunOutcome("error", null, "The function runner could not be reached. Try again in a moment.",
                logs.ToString(), calls.Count, clock.ElapsedMilliseconds, trace.Entries);
        }
    }

    /// <summary>
    /// Loads a deployment's code into a kept process of its tenant environment's sandbox, starting
    /// the sandbox if none runs (ADR 0041): the next call finds it warm. The function does not run;
    /// a TypeScript module's top-level code does, as on any first call, and gets no host calls.
    /// </summary>
    public async Task<bool> WarmAsync(RunTarget target, CancellationToken ct)
    {
        if (target.Deployment.Number <= 0) return false;
        using var rls = RlsScope.Environment(target.Deployment.TenantId, target.Deployment.EnvironmentId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var tenant = await LimitsAsync(target, ct);
        try
        {
            using var socket = await sockets(deadline.Token);
            var start = new JsonObject
            {
                ["type"] = "start",
                ["mode"] = "load",
                ["sandbox"] = $"{target.Deployment.TenantId:N}-{target.Deployment.EnvironmentId:N}",
                ["input"] = null,
                ["context"] = new JsonObject(),
                ["limits"] = new JsonObject { ["timeoutMs"] = 30_000, ["heapMb"] = Math.Min(target.Function.HeapMb ?? 128, tenant.HeapMb) },
                ["sandboxSize"] = tenant.SandboxSize,
                ["warm"] = $"{target.Deployment.TenantId:N}:{target.Deployment.Id:N}",
                ["codeHash"] = target.Artifacts.CodeHash(target),
            };
            if (target.Function.Runtime == FunctionManifest.Dotnet)
            {
                start["runtime"] = FunctionManifest.Dotnet;
                start["class"] = target.Bundle;
            }
            if (await KeepWarmSecondsAsync(target, deadline.Token) is { } keep) start["keepSeconds"] = Math.Min(keep, tenant.KeepSeconds);
            await SendAsync(socket, start, deadline.Token);
            var sentCode = false;
            while (await ReceiveAsync(socket, deadline.Token) is { } message)
            {
                switch (message["type"]?.GetValue<string>())
                {
                    case "need" when !sentCode:
                        sentCode = true;
                        await SendCodeAsync(socket, target.Artifacts.Code(target), deadline.Token);
                        break;
                    case "call":
                        await SendAsync(socket, new JsonObject
                        {
                            ["type"] = "reply", ["id"] = message["id"]?.DeepClone(), ["ok"] = false,
                            ["error"] = "A function makes no host calls while it is only being loaded.",
                        }, deadline.Token);
                        break;
                    case "done":
                        await CloseAsync(socket);
                        return message["status"]?.GetValue<string>() == "ok";
                    case "need":
                        await CloseAsync(socket);
                        return false;
                }
            }
            return false;
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private static void Append(StringBuilder logs, string level, string line)
    {
        if (logs.Length >= MaxLogChars) return;
        var entry = $"[{level}] {line}\n";
        logs.Append(entry.Length <= MaxLogChars - logs.Length ? entry : entry[..(MaxLogChars - logs.Length)]);
    }

    private static Task SendAsync(WebSocket socket, JsonObject message, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);

    /// <summary>The run's code, when the sandbox has not got it: one binary message, raw bytes and no base64.</summary>
    private static Task SendCodeAsync(WebSocket socket, byte[] code, CancellationToken ct) =>
        socket.SendAsync(code, WebSocketMessageType.Binary, true, ct);

    private static async Task<JsonObject?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var text = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            text.Write(buffer, 0, part.Count);
            if (text.Length > MaxMessageBytes) return null;
            if (part.EndOfMessage) break;
        }
        try
        {
            return JsonNode.Parse(text.ToArray()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task CloseAsync(WebSocket socket)
    {
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, wait.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            // The answer is in; how the socket ends is the runner's business.
        }
    }
}

/// <summary>
/// A run's host calls, as the editor shows them (workbench W3): op, arguments, ok or the error,
/// milliseconds. Recorded here, where every call passes, not in the sandbox. Never the results:
/// a secret's value or a record's contents are the reply, and stay out. Arguments are kept only
/// after what could carry a credential is gone: every value this run got from secrets.get,
/// wherever the function passed it on; an HTTP call's URL beyond its host (paths and queries
/// hold tokens: webhook URLs, bot APIs), its userinfo, its body, and every header but a few
/// harmless ones. Bounded: 200 calls, each at most 300 characters.
/// </summary>
public sealed class RunTrace
{
    public const int MaxEntries = 200;
    private const int MaxArgsChars = 300;
    private const string Hidden = "•••";
    private static readonly HashSet<string> HarmlessHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "accept", "accept-language", "accept-encoding", "content-type", "content-language", "user-agent",
        "cache-control", "if-none-match", "if-modified-since",
    };
    private static readonly System.Text.Json.JsonSerializerOptions Readable =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<string> _secrets = [];
    private int _omitted;

    public JsonArray Entries { get; } = [];

    public void Add(string op, JsonNode? args, JsonObject reply, TimeSpan elapsed)
    {
        if (Entries.Count >= MaxEntries)
        {
            // The marker takes the last entry's place, so that call is among the omitted too.
            _omitted += _omitted == 0 ? 2 : 1;
            Entries[^1] = new JsonObject { ["op"] = "…", ["args"] = $"{_omitted} more calls", ["ok"] = true, ["ms"] = 0 };
        }
        else
        {
            // Shown as text, never as markup: no need to escape what is not ASCII.
            var text = Scrub(Redact(op, args?.DeepClone())?.ToJsonString(Readable) ?? "null");
            Entries.Add(new JsonObject
            {
                ["op"] = op,
                ["args"] = text.Length > MaxArgsChars ? text[..MaxArgsChars] + "…" : text,
                ["ok"] = reply["ok"]?.GetValue<bool>() == true,
                ["error"] = reply["error"]?.DeepClone(),
                ["ms"] = (long)elapsed.TotalMilliseconds,
            });
        }
        // Remembered after this call's own entry: a later call that passes the value on is scrubbed.
        if (op == "secrets.get" && reply["result"] is JsonValue value && value.TryGetValue<string>(out var secret) && secret.Length >= 4)
        {
            _secrets.Add(secret);
            _secrets.Add(System.Text.Json.JsonEncodedText.Encode(secret, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString());
        }
    }

    private string Scrub(string text)
    {
        foreach (var secret in _secrets.Where(s => s.Length >= 4))
        {
            text = text.Replace(secret, Hidden, StringComparison.Ordinal);
        }
        return text;
    }

    private static JsonNode? Redact(string op, JsonNode? args)
    {
        if (op != "http.fetch" || args is not JsonObject call) return args;
        if (call["headers"] is JsonObject headers)
        {
            foreach (var name in headers.Select(h => h.Key).ToList())
            {
                if (!HarmlessHeaders.Contains(name)) headers[name] = Hidden;
            }
        }
        if (call["url"] is JsonValue url && url.TryGetValue<string>(out var text))
        {
            call["url"] = Uri.TryCreate(text, UriKind.Absolute, out var parsed)
                ? $"{parsed.Scheme}://{parsed.Host}{(parsed.IsDefaultPort ? "" : $":{parsed.Port}")}{(parsed.PathAndQuery.Length > 1 ? "/…" : "")}"
                : Hidden;
        }
        if (call["body"] is JsonValue body && body.TryGetValue<string>(out var content))
        {
            call["body"] = $"({content.Length} characters)";
        }
        if (call["bodyBase64"] is JsonValue bytes && bytes.TryGetValue<string>(out var encoded))
        {
            call["bodyBase64"] = $"({encoded.Length / 4 * 3} bytes)";
        }
        return call;
    }
}

/// <summary>A refused or failed host call, as the function sees it: an Error with this message.</summary>
public sealed class HostCallException(string message) : Exception(message);

/// <summary>A deployment's build, parsed: its functions and its bundles by name.</summary>
public sealed record DeploymentArtifacts(IReadOnlyList<FunctionSpec> Functions, IReadOnlyDictionary<string, string> Bundles)
{
    private readonly ConcurrentDictionary<string, byte[]> _code = new(StringComparer.Ordinal);

    /// <summary>
    /// A run's code as the sandbox takes it (ADR 0041): a line naming each part's size,
    /// <c>{"type":"code","parts":{"bundle":n}}</c> for TypeScript or <c>{"assembly":n,"pdb":n,"packages":[n]}</c>
    /// for the deployment's C#, then the parts' raw bytes in that order. Built once per deployment.
    /// </summary>
    public byte[] Code(RunTarget target) =>
        _code.GetOrAdd(target.Function.Runtime == FunctionManifest.Dotnet ? BuildOutput.DotnetAssembly : target.Function.Name, _ =>
        {
            var parts = new JsonObject();
            var chunks = new List<byte[]>();
            if (target.Function.Runtime == FunctionManifest.Dotnet)
            {
                chunks.Add(Convert.FromBase64String(target.Assembly ?? ""));
                parts["assembly"] = chunks[^1].Length;
                chunks.Add(target.Pdb is { Length: > 0 } pdb ? Convert.FromBase64String(pdb) : []);
                parts["pdb"] = chunks[^1].Length;
                var packages = new JsonArray();
                foreach (var package in target.Packages ?? [])
                {
                    chunks.Add(Convert.FromBase64String(package));
                    packages.Add(chunks[^1].Length);
                }
                parts["packages"] = packages;
            }
            else
            {
                chunks.Add(Encoding.UTF8.GetBytes(target.Bundle));
                parts["bundle"] = chunks[^1].Length;
            }
            var header = Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "code", ["parts"] = parts }.ToJsonString() + "\n");
            var message = new byte[header.Length + chunks.Sum(c => c.Length)];
            header.CopyTo(message, 0);
            var at = header.Length;
            foreach (var chunk in chunks)
            {
                chunk.CopyTo(message, at);
                at += chunk.Length;
            }
            return message;
        });

    private readonly ConcurrentDictionary<string, string> _hash = new(StringComparer.Ordinal);

    /// <summary>What a sandbox caches the code under (ADR 0041): hashed once, like <see cref="Code"/>.</summary>
    public string CodeHash(RunTarget target) =>
        _hash.GetOrAdd(target.Function.Runtime == FunctionManifest.Dotnet ? BuildOutput.DotnetAssembly : target.Function.Name, _ =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Code(target))));

    public static DeploymentArtifacts Parse(string manifest, string bundles) =>
        new(FunctionManifest.Deserialize(manifest), JsonSerializer.Deserialize<Dictionary<string, string>>(bundles) ?? []);
}

/// <summary>Finds what a run executes: the instance's live deployment, or a built one being tried out.</summary>
public static class RunTargets
{
    // A built deployment's manifest and bundles never change (only who vouched for it does), and
    // they are the bulk of it: a C# deployment carries its assembly, megabytes of base64. Parsed
    // once per deployment, not per call -- a page calling a dozen functions of a 143-function
    // deployment parsed 3.5 MB a dozen times at once and ran admin-api out of memory (2026-12-02).
    // Sized in characters; a draft (number 0) is built for one test and never kept.
    private static readonly MemoryCache Parsed = new(new MemoryCacheOptions { SizeLimit = 48_000_000 });

    // The first calls after a deploy arrive together: one read and parse serves them all.
    private static readonly ConcurrentDictionary<Guid, Lazy<Task<DeploymentArtifacts>>> Loading = new();

    /// <summary>A deployment row without its manifest and bundles, for <see cref="ArtifactsAsync"/>.</summary>
    public static IQueryable<FunctionDeployment> Slim(IQueryable<FunctionDeployment> deployments) =>
        deployments.AsNoTracking().Select(d => new FunctionDeployment
        {
            Id = d.Id, TenantId = d.TenantId, EnvironmentId = d.EnvironmentId, InstanceId = d.InstanceId,
            Number = d.Number, Status = d.Status, VouchedPermissions = d.VouchedPermissions,
        });

    /// <summary>A built deployment's artifacts, from the cache or read once from the database.</summary>
    public static async Task<DeploymentArtifacts> ArtifactsAsync(IServiceProvider services, FunctionDeployment deployment, CancellationToken ct)
    {
        if (Parsed.TryGetValue(deployment.Id, out DeploymentArtifacts? known))
        {
            return known!;
        }
        var load = Loading.GetOrAdd(deployment.Id, _ => new Lazy<Task<DeploymentArtifacts>>(async () =>
        {
            // Neither the caller's token nor its scope: the others waiting on this read would fail with it.
            using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateScope();
            using var rls = RlsScope.Environment(deployment.TenantId, deployment.EnvironmentId);
            var db = scope.ServiceProvider.GetRequiredService<FunctionsDbContext>();
            var built = await db.Deployments.IgnoreTenantFilter().AsNoTracking().Where(d => d.Id == deployment.Id)
                .Select(d => new { d.Manifest, d.Bundles }).FirstAsync(CancellationToken.None);
            return Remember(deployment, built.Manifest, built.Bundles);
        }));
        try
        {
            return await load.Value.WaitAsync(ct);
        }
        finally
        {
            Loading.TryRemove(KeyValuePair.Create(deployment.Id, load));
        }
    }

    /// <summary>The artifacts of a deployment read whole, or of a draft.</summary>
    public static DeploymentArtifacts Artifacts(FunctionDeployment deployment) =>
        Parsed.TryGetValue(deployment.Id, out DeploymentArtifacts? known) ? known! : Remember(deployment, deployment.Manifest, deployment.Bundles);

    private static DeploymentArtifacts Remember(FunctionDeployment deployment, string manifest, string bundles)
    {
        var artifacts = DeploymentArtifacts.Parse(manifest, bundles);
        if (deployment.Number > 0)
        {
            Parsed.Set(deployment.Id, artifacts, new MemoryCacheEntryOptions
            {
                Size = manifest.Length + bundles.Length,
                SlidingExpiration = TimeSpan.FromMinutes(30),
            });
        }
        return artifacts;
    }

    public static RunTarget? Of(FunctionDeployment deployment, string function, IReadOnlyCollection<string> vouched) =>
        Of(deployment, Artifacts(deployment), function, vouched);

    public static RunTarget? Of(FunctionDeployment deployment, DeploymentArtifacts artifacts, string function, IReadOnlyCollection<string> vouched)
    {
        var spec = artifacts.Functions.FirstOrDefault(f => f.Name == function);
        var bundles = artifacts.Bundles;
        return spec is not null && bundles.TryGetValue(function, out var bundle)
            ? new RunTarget(deployment, spec, vouched, bundle,
                bundles.GetValueOrDefault(BuildOutput.DotnetAssembly), bundles.GetValueOrDefault(BuildOutput.DotnetPdb),
                bundles.GetValueOrDefault(function + ".map"),
                spec.Runtime == FunctionManifest.Dotnet
                    ? bundles.Where(b => b.Key.StartsWith(BuildOutput.NuGetPrefix, StringComparison.Ordinal)).OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => b.Value).ToList()
                    : null,
                artifacts)
            : null;
    }

    /// <summary>Thrown for an input the caller got wrong.</summary>
    public static ContractValidationException NoSuchFunction(string name) => new($"There is no function '{name}' in this deployment.");
}
