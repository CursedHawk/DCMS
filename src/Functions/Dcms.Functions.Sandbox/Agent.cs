using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dcms.Functions.Sandbox;

/// <summary>What one sandbox may run, and with what (ADR 0041).</summary>
public sealed class AgentOptions
{
    public string DenoPath { get; set; } = "deno";
    public string SessionHarnessPath { get; set; } = "";
    public string DotnetPath { get; set; } = "dotnet";

    /// <summary>Dcms.Functions.Worker.dll, the C# worker.</summary>
    public string WorkerPath { get; set; } = "";

    /// <summary>RLIMIT_DATA for each Deno process, before its heap: Deno's own start-up reserves most of it.</summary>
    public int DataLimitMegabytes { get; set; } = 640;

    /// <summary>RLIMIT_DATA for a C# worker beyond its GC heap: the runtime, the JIT and native buffers.</summary>
    public int DotnetDataLimitMegabytes { get; set; } = 512;

    /// <summary>Processes at once, running or kept: a run waits for a slot, and a kept process gives up its slot first.</summary>
    public int MaxSessions { get; set; } = 4;

    /// <summary>How many runs one kept process serves before it is replaced (#607); 0 keeps none.</summary>
    public int MaxWarmRuns { get; set; } = 500;

    /// <summary>How long a kept process, or a deployment's code, may sit unused.</summary>
    public int WarmIdleSeconds { get; set; } = 300;

    /// <summary>
    /// How long a deployment's last kept process, and its code, may sit unused: a page after a pause
    /// finds it warm. 0 is <see cref="WarmIdleSeconds"/>; a sandbox sets its own lifetime.
    /// </summary>
    public int KeepLastSeconds { get; set; }

    /// <summary>Keep one C# process started and waiting for code, so a cold run skips the runtime's start.</summary>
    public bool Spare { get; set; }

    public int MaxMessageBytes { get; set; } = 8 * 1024 * 1024;
    public long MaxStartBytes { get; set; } = 80L * 1024 * 1024;

    /// <summary>Where the egress authority (the C# worker's HTTPS) is written; a fresh temp directory when empty.</summary>
    public string? EgressDirectory { get; set; }

    /// <summary>
    /// The tenant environment this sandbox is, said first on every connection. The socket's
    /// directory is writable by the code inside, which could point it at another sandbox's
    /// socket; script-runner refuses an agent that names any sandbox but the one it meant.
    /// </summary>
    public string SandboxKey { get; set; } = "";
}

/// <summary>
/// Runs functions inside one tenant environment's sandbox (SR4, ADR 0041). Each connection is one
/// run, in JSON lines, after the agent's own first line, <c>{"type":"hello","sandbox"}</c>:
/// <list type="bullet">
/// <item>in: <c>{"type":"start","runtime","mode","class","input","context","heapMb","warm","keepSeconds","codeHash"}</c>,
/// <c>mode</c> being <c>run</c>, <c>describe</c> or <c>load</c> (code loaded, nothing run, the process kept);
/// out, when the code is not here yet: <c>{"type":"need"}</c>, answered by the code as <see cref="CodeParts"/>
/// (a line naming its parts' sizes, then their bytes), which is kept by its hash;</item>
/// <item>then the run's own lines, both ways, as its process speaks them: <c>call</c> and <c>log</c> out, <c>reply</c> in,
/// and last <c>done</c>, which this writes itself when the process dies without one.</item>
/// </list>
/// Closing the connection before <c>done</c> ends the run: that is how script-runner, which holds
/// every budget and the deadline, stops one. Nothing here checks a host call; the caller's broker does.
/// </summary>
public sealed partial class Agent : IDisposable
{
    [GeneratedRegex(@"\b(?:[A-Z][A-Za-z]*Error|Error|Uncaught|ExitStatus|Aborted|OutOfMemoryException|Fatal|Check failed)\b")]
    private static partial Regex ErrorName();

    private const string DonePrefix = "{\"type\":\"done\"";
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly AgentOptions _o;
    private readonly Action<string> _warn;
    private readonly SemaphoreSlim _gate;
    private readonly Timer _sweeper;
    private readonly Dictionary<string, Stack<Worker>> _idle = new(StringComparer.Ordinal);

    /// <summary>Each deployment's code as it came (<see cref="CodeParts"/>): its parts' sizes, and their bytes.</summary>
    private readonly ConcurrentDictionary<string, (string Parts, byte[] Bytes, long UsedAt, long KeepMs)> _code = new(StringComparer.Ordinal);

    /// <summary>
    /// How long each deployment wants its last kept process (its app instance's "keep warm", sent as
    /// <c>keepSeconds</c>), and when it last ran: what the sweep and the sandbox's own exit go by.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long KeepMs, long UsedAt)> _keep = new(StringComparer.Ordinal);

    /// <summary>The longest an app instance may keep warm: 24 hours.</summary>
    private const int MaxKeepSeconds = 24 * 60 * 60;

    private long DefaultKeepMs => (_o.KeepLastSeconds > 0 ? _o.KeepLastSeconds : _o.WarmIdleSeconds) * 1000L;

    /// <summary>Code came in since the last full collection (see <see cref="Sweep"/>).</summary>
    private int _newCode;

    /// <summary>The C# process started ahead (<see cref="AgentOptions.Spare"/>), under the <c>_idle</c> lock.</summary>
    private Worker? _spare;

    /// <summary>The heap a spare is started with: a run's default (FunctionRunner), which most runs ask for.</summary>
    private const int SpareHeap = 128;
    /// <summary>Where the egress authority is written, in the background from the start (see <see cref="WriteEgressAuthority"/>).</summary>
    private readonly string _egress;

    public Agent(AgentOptions options, Action<string>? warn = null)
    {
        _o = options;
        _warn = warn ?? (message => Console.Error.WriteLine(message));
        _gate = new SemaphoreSlim(_o.MaxSessions);
        _egress = string.IsNullOrEmpty(_o.EgressDirectory) ? Directory.CreateTempSubdirectory("egress-").FullName : _o.EgressDirectory;
        _ = Task.Run(WriteEgressAuthority);
        // Often: a kept process found busy while idle is retired by this (#607).
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        if (_o.Spare) _ = Task.Run(StartSpare);
    }

    /// <summary>Kept processes go with the agent.</summary>
    public void Dispose()
    {
        _sweeper.Dispose();
        List<Worker> all;
        lock (_idle)
        {
            all = [.. _idle.Values.SelectMany(s => s), .. _spare is { } spare ? [spare] : Array.Empty<Worker>()];
            _idle.Clear();
            _spare = null;
        }
        foreach (var worker in all) Retire(worker);
    }

    public async Task ListenAsync(string socketPath, CancellationToken ct)
    {
        File.Delete(socketPath);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(64);
        while (!ct.IsCancellationRequested)
        {
            var socket = await listener.AcceptAsync(ct);
            _ = ServeAsync(socket);
        }
    }

    private int _active;
    private long _lastRun = Environment.TickCount64;

    /// <summary>How long no run has been going: what the sandbox's idle exit is decided by.</summary>
    public TimeSpan Idle => Volatile.Read(ref _active) > 0
        ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastRun));

    /// <summary>
    /// Whether the sandbox may end: nothing has run for <paramref name="idle"/>, and no app instance
    /// asked to be kept warm for longer than it has been unused.
    /// </summary>
    public bool Expired(TimeSpan idle)
    {
        if (Idle < idle) return false;
        var now = Environment.TickCount64;
        return _keep.Values.All(k => k.UsedAt + k.KeepMs <= now);
    }

    private async Task ServeAsync(Socket socket)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        Interlocked.Increment(ref _active);
        try
        {
            await WriteAsync(stream, new JsonObject { ["type"] = "hello", ["sandbox"] = _o.SandboxKey }.ToJsonString());
            await RunAsync(stream);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The caller went: the run, if any, was ended with it.
        }
        finally
        {
            Interlocked.Exchange(ref _lastRun, Environment.TickCount64);
            Interlocked.Decrement(ref _active);
        }
    }

    private async Task RunAsync(Stream connection)
    {
        var caller = new LineReader(connection, (int)Math.Min(_o.MaxStartBytes, int.MaxValue - 1));
        if (Parse(await caller.ReadAsync(CancellationToken.None)) is not { } start || Text(start["type"]) != "start"
            || Text(start["codeHash"]) is not { Length: > 0 and <= 128 } hash)
        {
            await WriteAsync(connection, Done("A run must begin with a start message.", limit: false));
            return;
        }
        var dotnet = Text(start["runtime"]) == "dotnet";
        var heap = start["heapMb"] is JsonValue h && h.TryGetValue<int>(out var mb) ? Math.Clamp(mb, 32, 4096) : 128;

        if (!_code.TryGetValue(hash, out var code))
        {
            await WriteAsync(connection, "{\"type\":\"need\"}");
            // A header naming its parts' sizes, then their bytes (CodeParts).
            if (Parse(await caller.ReadAsync(CancellationToken.None)) is not { } header || Text(header["type"]) != "code"
                || header["parts"] is not JsonObject parts || CodeParts.Size(parts) is not (>= 0 and var size) || size > _o.MaxStartBytes
                || await caller.ReadBytesAsync((int)size, CancellationToken.None) is not { } bytes)
            {
                return;
            }
            code = (parts.ToJsonString(), bytes, 0, 0);
            Volatile.Write(ref _newCode, 1);
        }
        var now = Environment.TickCount64;
        var keepMs = start["keepSeconds"] is JsonValue k && k.TryGetValue<int>(out var keep)
            ? Math.Clamp(keep, _o.WarmIdleSeconds, MaxKeepSeconds) * 1000L
            : DefaultKeepMs;
        _code[hash] = code with { UsedAt = now, KeepMs = Math.Max(code.KeepMs, keepMs) };

        // A deployment's runs go to a process kept for it (#607, ADR 0041): only ever its own code.
        var warmKey = _o.MaxWarmRuns > 0 && Text(start["warm"]) is { Length: > 0 and <= 200 } owner ? $"{owner}:{hash}:{heap}" : null;
        if (warmKey is not null) _keep[warmKey] = (keepMs, now);
        var worker = warmKey is null ? null : TakeIdle(warmKey);
        var reused = worker is not null;
        var tookSpare = false;
        if (worker is null)
        {
            worker = dotnet && heap == SpareHeap ? TakeSpare() : null;
            if (worker is null)
            {
                await AcquireSlotAsync();
                worker = Spawn(dotnet, heap);
            }
            else
            {
                tookSpare = true;
            }
        }
        var returned = false;
        var why = "it ended without an answer";
        try
        {
            worker.Runs++;
            var head = new JsonObject
            {
                ["type"] = "start",
                ["mode"] = Text(start["mode"]) is "describe" or "load" ? Text(start["mode"]) : "run",
                ["class"] = Text(start["class"]),
                ["input"] = start["input"]?.DeepClone(),
                ["context"] = start["context"]?.DeepClone(),
                ["serve"] = warmKey is not null,
            };
            if (!reused)
            {
                // A new process gets the code after its start line: the parts' sizes here, their bytes next.
                head["code"] = JsonNode.Parse(code.Parts);
            }
            try
            {
                var stdin = worker.Process.StandardInput.BaseStream;
                await stdin.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(head, Relaxed));
                await stdin.WriteAsync("\n"u8.ToArray());
                if (!reused) await stdin.WriteAsync(code.Bytes);
                await stdin.FlushAsync();
            }
            catch (IOException)
            {
                // The process ended before taking its start message: its exit says why, below.
            }

            using var ended = new CancellationTokenSource();
            var run = new RunState();
            var replies = RelayRepliesAsync(caller, worker, run, ended.Token);
            string? done = null;
            while (await worker.Output.ReadAsync(CancellationToken.None) is { } line)
            {
                if (line.StartsWith(DonePrefix, StringComparison.Ordinal))
                {
                    done = line;
                    break;
                }
                await WriteAsync(connection, line);
            }
            if (done is not null)
            {
                // Before the answer is sent: the caller closes as soon as it has it, which is no
                // reason to kill, and may start its next run at once, which should find this process.
                // A caller that went before the answer took the process with it.
                var callerGone = replies.IsCompleted;
                run.Answered = true;
                await ended.CancelAsync();
                // Kept only while healthy: a limit hit, a run budget spent or a crash retires it.
                var limit = Parse(done)?["limit"]?.GetValueKind() == JsonValueKind.True;
                why = callerGone ? "its caller left before the answer" : worker.Process.HasExited ? "it exited"
                    : worker.Runs >= _o.MaxWarmRuns ? $"it served {_o.MaxWarmRuns} runs" : limit ? "its run hit a limit" : why;
                if (warmKey is not null && !callerGone && !worker.Process.HasExited && worker.Runs < _o.MaxWarmRuns && !limit)
                {
                    ReturnIdle(warmKey, worker);
                    returned = true;
                }
                await WriteAsync(connection, done);
                return;
            }
            // Its output ended without an answer: it died, or the caller ended the run (and so it).
            await worker.Process.WaitForExitAsync();
            await WriteAsync(connection, Exited(worker.Process.ExitCode, await worker.Stderr, heap));
        }
        finally
        {
            if (!returned)
            {
                // Each of these costs the deployment's next run a cold start: worth a line.
                if (warmKey is not null) _warn($"A kept function process was retired after {worker.Runs} runs: {why}.");
                Retire(worker);
            }
            // Replaced once this run is over, not while it starts: on a cold sandbox the new spare's
            // start took CPU from the very run that needed it (~0.7 s on dev).
            if (tookSpare) _ = Task.Run(StartSpare);
        }
    }

    /// <summary>
    /// The caller to the process: replies to host calls. The caller closing the connection before the
    /// run's done line ends the run (its deadline or a budget it broke): the process is killed.
    /// </summary>
    private static async Task RelayRepliesAsync(LineReader caller, Worker worker, RunState run, CancellationToken ended)
    {
        try
        {
            while (await caller.ReadAsync(ended) is { } line)
            {
                await worker.Process.StandardInput.WriteAsync((line + "\n").AsMemory(), ended);
                await worker.Process.StandardInput.FlushAsync(ended);
            }
            if (!run.Answered) Confined.Kill(worker.Process);
        }
        catch (OperationCanceledException)
        {
            // The run answered: the caller's next line belongs to no run.
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            if (!run.Answered) Confined.Kill(worker.Process);
        }
    }

    /// <summary>Whether the run has its answer, which the caller closing after it must not undo.</summary>
    private sealed class RunState
    {
        public volatile bool Answered;
    }

    /// <summary>Why a process ended without a done line, as the run's own done.</summary>
    private string Exited(int exitCode, string errors, int heap)
    {
        // 133: V8 aborted (SIGTRAP) at its heap limit; 134: an abort — V8's fatal out-of-memory, or .NET
        // failing fast on its heap limit or a stack overflow; 137: the kernel's OOM killer. V8's
        // fatal-error path ("# Fatal error ... Check failed", exit 1) is a commit refused under the
        // process's data limit: memory too.
        if (exitCode is 133 or 134 or 137 || errors.Contains("heap limit", StringComparison.OrdinalIgnoreCase)
            || errors.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || errors.Contains("Stack overflow", StringComparison.Ordinal)
            || errors.Contains("# Fatal", StringComparison.Ordinal) || errors.Contains("Fatal JavaScript", StringComparison.Ordinal))
        {
            return Done($"The function used more than {heap} MB of memory, or its stack.", limit: true);
        }
        // The exit code only: stderr can quote the function and its data, and logs leave this box.
        _warn($"A function process exited with {exitCode} ({errors.Length} characters on stderr).");
        // Which errors it died of, by class name only (never their messages).
        var died = string.Join(", ", ErrorName().Matches(errors).Select(m => m.Value).Distinct().Take(3));
        return Done($"The function could not run (exit {exitCode}{(died.Length > 0 ? $": {died}" : "")}).", limit: false);
    }

    private static string Done(string error, bool limit) =>
        new JsonObject { ["type"] = "done", ["ok"] = false, ["error"] = error, ["limit"] = limit }.ToJsonString();

    /// <summary>One process and what reads it: for one run, or kept for a deployment's runs (#607).</summary>
    private sealed class Worker(Process process, DirectoryInfo home, LineReader output, Task<string> stderr)
    {
        public Process Process { get; } = process;
        public DirectoryInfo Home { get; } = home;
        public LineReader Output { get; } = output;
        public Task<string> Stderr { get; } = stderr;
        public int Runs { get; set; }
        public long IdleSince { get; set; }
        public TimeSpan SampleCpu { get; set; }
        public long SampleAt { get; set; }

        /// <summary>Why <see cref="BusyWhileIdle"/> last said so, for the log.</summary>
        public string? Busy { get; private set; }

        /// <summary>
        /// A kept process must be quiet between runs: work it left running (a timer, a background
        /// task) would escape the run's wall-time limit, so it retires the process. The runtime's
        /// own work after a run (tiered JIT, a collection) comes in bursts: ~200 ms once, ~2 s after
        /// a run on dev, which a 200 ms total took for the function's and retired every few runs.
        /// So what counts is the rate, over a second at least: past half a CPU is the function's.
        /// </summary>
        public bool BusyWhileIdle()
        {
            try
            {
                Process.Refresh();
                if (Process.HasExited) return true;
                var now = Environment.TickCount64;
                var elapsed = now - SampleAt;
                if (elapsed < 1000) return false;
                var cpu = Process.TotalProcessorTime;
                var spent = (cpu - SampleCpu).TotalMilliseconds;
                var busy = spent > elapsed / 2.0;
                if (busy) Busy = $"{spent:F0} ms of CPU in {elapsed} ms";
                (SampleCpu, SampleAt) = (cpu, now);
                return busy;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    private Worker Spawn(bool dotnet, int heap)
    {
        var home = Directory.CreateTempSubdirectory("fn-");
        try
        {
            var process = dotnet
                ? Confined.Start(_o.DotnetPath, [_o.WorkerPath],
                    (_o.DotnetDataLimitMegabytes + (long)heap) * 1024 * 1024,
                    new Dictionary<string, string>
                    {
                        // The run's heap, as V8's --max-old-space-size is for TypeScript: past it, OutOfMemoryException.
                        ["DOTNET_GCHeapHardLimit"] = $"0x{(long)heap * 1024 * 1024:X}",
                        // No diagnostics IPC: no socket a function could reach the runtime through.
                        ["DOTNET_EnableDiagnostics"] = "0",
                        ["DOTNET_gcServer"] = "0",
                        // Precompiled (ReadyToRun) code is used as it is, and what has none is compiled once,
                        // fully, in the run that needs it. With tiering on, .NET recompiled hot code in bursts
                        // after a run (up to ~1 s on dev, hr-system), slow on one CPU and taken for work the
                        // function left running: the warm process was retired and the next page cold.
                        ["DOTNET_TieredCompilation"] = "0",
                        ["HOME"] = home.FullName,
                        ["TMPDIR"] = home.FullName,
                        ["SSL_CERT_FILE"] = Path.Combine(_egress, "ca.pem"),
                        ["DCMS_EGRESS_CA_KEY"] = Path.Combine(_egress, "ca.key"),
                    })
                : Confined.Start(_o.DenoPath,
                    ["run", "--no-prompt", "--no-remote", "--no-npm", "--no-config", "--no-lock",
                     $"--v8-flags=--max-old-space-size={heap}", _o.SessionHarnessPath],
                    (_o.DataLimitMegabytes + 2L * heap) * 1024 * 1024,
                    new Dictionary<string, string> { ["DENO_DIR"] = home.FullName });
            return new Worker(process, home, new LineReader(process.StandardOutput.BaseStream, _o.MaxMessageBytes),
                // Enough for an out-of-memory report, whose GC trace comes before the line that says so.
                Confined.ReadBoundedAsync(process.StandardError, 64_000, onOverflow: null));
        }
        catch
        {
            home.Delete(recursive: true);
            _gate.Release();
            throw;
        }
    }

    /// <summary>
    /// The sandbox's HTTPS authority (ADR 0041), made here and in the background: it was a .NET
    /// process of its own run before the first worker, ~0.5 s of every cold start under gVisor.
    /// Workers wait for it only when they first need it. Each file appears whole (moved into place).
    /// </summary>
    private void WriteEgressAuthority()
    {
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=DCMS function egress", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using var authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            Directory.CreateDirectory(_egress);
            Place("ca.key", key.ExportPkcs8PrivateKeyPem());
            Place("ca.pem", authority.ExportCertificatePem());
        }
        catch (Exception e)
        {
            _warn($"The egress authority was not written: {e.Message}");
        }

        void Place(string name, string text)
        {
            var temporary = Path.Combine(_egress, $".{name}.tmp");
            File.WriteAllText(temporary, text);
            File.Move(temporary, Path.Combine(_egress, name), overwrite: true);
        }
    }

    /// <summary>
    /// A slot for a new process. Kept processes hold theirs, so the sandbox never runs more than
    /// MaxSessions: when every slot is taken and some are only idle, the longest idle goes.
    /// </summary>
    private async Task AcquireSlotAsync()
    {
        while (!await _gate.WaitAsync(0))
        {
            if (!RetireOldestIdle())
            {
                await _gate.WaitAsync();
                return;
            }
        }
    }

    private Worker? TakeSpare()
    {
        Worker? spare;
        lock (_idle)
        {
            spare = _spare;
            _spare = null;
        }
        if (spare is null || !spare.Process.HasExited) return spare;
        Retire(spare);
        return null;
    }

    /// <summary>Starts a spare C# process if there is none and a slot is free: never at a run's expense.</summary>
    private void StartSpare()
    {
        lock (_idle)
        {
            if (_spare is not null) return;
        }
        if (!_gate.Wait(0)) return;
        Worker worker;
        try
        {
            worker = Spawn(dotnet: true, SpareHeap);
        }
        catch (Exception e)
        {
            // Spawn gave its slot back.
            _warn($"A spare function process could not start: {e.Message}");
            return;
        }
        lock (_idle)
        {
            if (_spare is null)
            {
                _spare = worker;
                return;
            }
        }
        Retire(worker);
    }

    private Worker? TakeIdle(string key)
    {
        lock (_idle)
        {
            while (_idle.TryGetValue(key, out var stack) && stack.TryPop(out var worker))
            {
                if (stack.Count == 0) _idle.Remove(key);
                if (!worker.BusyWhileIdle()) return worker;
                _warn($"A kept function process was busy while idle ({worker.Busy ?? "it had exited"}); retired.");
                Retire(worker);
            }
            return null;
        }
    }

    private void ReturnIdle(string key, Worker worker)
    {
        worker.IdleSince = Environment.TickCount64;
        try
        {
            worker.Process.Refresh();
            (worker.SampleCpu, worker.SampleAt) = (worker.Process.TotalProcessorTime, worker.IdleSince);
        }
        catch (InvalidOperationException)
        {
            Retire(worker);
            return;
        }
        lock (_idle)
        {
            if (!_idle.TryGetValue(key, out var stack)) _idle[key] = stack = new Stack<Worker>();
            stack.Push(worker);
        }
    }

    private bool RetireOldestIdle()
    {
        Worker? oldest = null;
        lock (_idle)
        {
            // A spare is cheaper to lose than a process with a deployment loaded.
            if (_spare is { } spare)
            {
                _spare = null;
                oldest = spare;
            }
        }
        if (oldest is not null)
        {
            Retire(oldest);
            return true;
        }
        lock (_idle)
        {
            foreach (var stack in _idle.Values)
            {
                foreach (var worker in stack)
                {
                    if (oldest is null || worker.IdleSince < oldest.IdleSince) oldest = worker;
                }
            }
            if (oldest is null) return false;
            Remove(w => w == oldest);
        }
        _warn($"Every process slot was taken: the longest-idle kept process ({oldest.Runs} runs) was retired.");
        Retire(oldest);
        return true;
    }

    /// <summary>Kept processes idle too long or busy while idle are retired, and code no run has used for as long is dropped.</summary>
    public void Sweep()
    {
        var now = Environment.TickCount64;
        var limit = now - _o.WarmIdleSeconds * 1000L;
        List<Worker> stale = [];
        lock (_idle)
        {
            foreach (var (key, stack) in _idle)
            {
                // The one used last stays as long as its app instance keeps warm (the sandbox's own
                // lifetime unless set): the next page after a pause finds it warm.
                var keepLimit = now - (_keep.TryGetValue(key, out var keep) ? keep.KeepMs : DefaultKeepMs);
                var last = stack.MaxBy(w => w.IdleSince);
                stale.AddRange(stack.Where(w => w.IdleSince < (w == last ? keepLimit : limit) || w.BusyWhileIdle()));
            }
            Remove(stale.Contains);
            foreach (var (key, keep) in _keep)
            {
                if (keep.UsedAt + keep.KeepMs < now && !_idle.ContainsKey(key)) _keep.TryRemove(key, out _);
            }
        }
        foreach (var worker in stale)
        {
            if (worker.Busy is { } busy) _warn($"A kept function process was busy while idle ({busy}); retired.");
            Retire(worker);
        }
        // After a pause the extra warm processes go: a spare in a freed slot serves the next page's cold calls.
        if (_o.Spare && stale.Count > 0) StartSpare();
        foreach (var (hash, code) in _code)
        {
            // As long as a process that has it may be kept: reusing it needs no code sent again.
            if (code.UsedAt + Math.Max(code.KeepMs, DefaultKeepMs) < now && _code.TryRemove(hash, out _)) Volatile.Write(ref _newCode, 1);
        }
        // Code comes and goes as megabyte arrays on the large-object heap, freed only by a full
        // collection, which an idle agent never runs (as JSON text: 62 MB held for a 5 MB deployment).
        // Collected once no run is going, when nothing holds them and no run is paused.
        if (Volatile.Read(ref _active) == 0 && Interlocked.Exchange(ref _newCode, 0) == 1)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }

    /// <summary>Takes the matching processes out of the idle lists; the caller holds the lock.</summary>
    private void Remove(Func<Worker, bool> match)
    {
        foreach (var (key, stack) in _idle.ToList())
        {
            var kept = new Stack<Worker>(stack.Where(w => !match(w)).Reverse());
            if (kept.Count == 0) _idle.Remove(key);
            else _idle[key] = kept;
        }
    }

    private void Retire(Worker worker)
    {
        if (!worker.Process.HasExited)
        {
            Confined.Kill(worker.Process);
        }
        worker.Process.Dispose();
        try
        {
            worker.Home.Delete(recursive: true);
        }
        catch (IOException e)
        {
            _warn($"Could not delete {worker.Home.FullName}: {e.Message}");
        }
        _gate.Release();
    }

    private static async Task WriteAsync(Stream stream, string line)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        await stream.FlushAsync();
    }

    private static JsonObject? Parse(string? text)
    {
        if (text is null) return null;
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
}
