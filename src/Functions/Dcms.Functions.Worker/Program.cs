using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dcms.Functions;
using Dcms.Functions.Worker;

// stdin:  {"type":"start","mode":"run"|"load","code":{"assembly":n,"pdb":n,"packages":[n]},"codeHash":"…","class":"Ns.Class","input":…,"context":{…},"serve":bool}
//         followed by the code's bytes when it names them (a kept process gets them with its first start only);
//         or, as the tests send it, "assembly"/"pdb"/"packages" in base64
//         then {"type":"reply","id":n,"ok":true,"result":…} | {"type":"reply","id":n,"ok":false,"error":"…"}
// stdout: {"type":"call","id":n,"op":"…","args":…} | {"type":"log","level":"…","message":"…"}
//         and last {"type":"done","ok":true,"result":…} | {"type":"done","ok":false,"error":"…","limit":bool}
// The protocol of dotnet-harness.js (ADR 0030), which this replaces: the agent cannot tell them apart.
if (args is ["--egress-ca", var directory])
{
    EgressProxy.WriteAuthority(directory);
    return;
}
var host = new Host(Console.OpenStandardOutput());
Console.SetOut(new LogWriter(host, "log"));
Console.SetError(new LogWriter(host, "error"));
EgressProxy.Install();
host.Serve(Console.OpenStandardInput());
// The caller closed stdin: nothing more will come, and nothing a function left running may go on.
Environment.Exit(0);

namespace Dcms.Functions.Worker
{
    /// <summary>
    /// One deployment's C# functions, run one at a time (#607: kept for the deployment's next runs,
    /// statics and all). Host calls go out as lines on stdout and come back on stdin; the agent and
    /// script-runner relay them to the caller's broker, which checks every one.
    /// </summary>
    internal sealed class Host(Stream stdout)
    {
        private readonly Lock _write = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _pending = new();
        private int _nextId;
        private volatile bool _running;
        private Tenant? _tenant;

        public void Write(JsonObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            lock (_write)
            {
                stdout.Write(bytes);
                stdout.Flush();
            }
        }

        /// <summary>Between runs a kept process has no run: what code left running gets no log and no host calls.</summary>
        public void Log(string level, string message)
        {
            if (_running) Write(new JsonObject { ["type"] = "log", ["level"] = level, ["message"] = message });
        }

        /// <summary>
        /// Read on this (the main) thread, blocking: never on the thread pool, which a sandbox with one
        /// CPU starts with one thread of. A pool thread parked on stdin left each run waiting for the
        /// pool's next thread, ~500 ms (SR4 spike on gVisor).
        /// </summary>
        public void Serve(Stream stdin)
        {
            var reader = new Input(stdin);
            while (Next(reader))
            {
            }
        }

        /// <summary>
        /// One line, in a frame of its own: the first start line carries the deployment's code (megabytes),
        /// which a frame kept across the loop would hold on to.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool Next(Input reader)
        {
            if (reader.ReadLine() is not { } line) return false;
            if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject message) return true;
            switch (message["type"]?.GetValue<string>())
            {
                case "start":
                    // Its code's bytes follow its line, read here before anything else on the stream.
                    var code = message["code"] is JsonObject parts ? Code.Read(parts, reader) : null;
                    // On the pool: a function that blocks on a host call (.Result) must not block the
                    // reading of the reply it waits for.
                    _ = Task.Run(() => RunAsync(message, code));
                    break;
                case "reply" when message["id"]?.GetValue<int>() is { } id && _pending.TryRemove(id, out var waiting):
                    if (message["ok"]?.GetValue<bool>() == true) waiting.TrySetResult(message["result"]?.ToJsonString() ?? "null");
                    else waiting.TrySetException(new HostException(message["error"]?.GetValue<string>() ?? "The host refused the call."));
                    break;
            }
            return true;
        }

        private Task<string> CallAsync(string op, string args)
        {
            if (!_running) return Task.FromException<string>(new HostException("The run is over."));
            var id = Interlocked.Increment(ref _nextId);
            var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = waiting;
            Write(new JsonObject { ["type"] = "call", ["id"] = id, ["op"] = op, ["args"] = JsonNode.Parse(args) });
            return waiting.Task;
        }

        private async Task RunAsync(JsonObject start, Code? code)
        {
            _running = true;
            var loaded = false;
            JsonObject done;
            try
            {
                var mode = start["mode"]?.GetValue<string>() ?? "run";
                if (mode is not ("run" or "load"))
                {
                    throw new InvalidOperationException("A C# function is described by its build, not by running it.");
                }
                // A kept process gets the assembly with its first run only: the rest reuse it.
                code ??= Code.FromBase64(start);
                if (code is not null)
                {
                    loaded = true;
                    _tenant = Tenant.Load(code, start["codeHash"]?.GetValue<string>());
                }
                var tenant = _tenant ?? throw new InvalidOperationException("No assembly was loaded.");
                // Loaded ahead of its first call (ADR 0041): ready, and nothing of the tenant's has run.
                done = mode == "load" ? new JsonObject { ["type"] = "done", ["ok"] = true, ["result"] = null } : await tenant.RunAsync(start["class"]?.GetValue<string>() ?? "", start["input"]?.DeepClone(),
                    start["context"]?.DeepClone() as JsonObject, CallAsync, Log);
            }
            catch (Exception e)
            {
                done = Tenant.Failed(e, _tenant);
            }
            _running = false;
            // Calls still waiting belong to the run that ended: refuse them rather than answer them later.
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var waiting)) waiting.TrySetException(new HostException("The run is over."));
            }
            // "type" first: the agent knows a done line by its start.
            Write(done);
            if (start["serve"]?.GetValue<bool>() != true) Environment.Exit(0);
            if (loaded)
            {
                // The code's line, its parse and its base64 stay on the large-object heap until a full
                // collection, which an idle process never runs: ~2-3x the code, kept for the process's
                // life. Shortly after, not now: this run's frames still hold them.
                _ = Task.Delay(1000).ContinueWith(
                    _ => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true), TaskScheduler.Default);
            }
        }
    }

    /// <summary>The tenant's assembly and its NuGet packages (ADR 0031), in a load context of their own.</summary>
    internal sealed class Tenant(Assembly assembly, byte[] pdb)
    {
        public Assembly Assembly { get; } = assembly;

        /// <summary>
        /// Loads the deployment from files: a ReadyToRun image's native code is used only when it is
        /// loaded from a path (from a stream, every method is JIT-compiled again). The files are
        /// written once per code, under its hash, for every warm process of that deployment.
        /// </summary>
        public static Tenant Load(Code code, string? codeHash)
        {
            var hash = codeHash is { Length: >= 32 } h && h.All(char.IsAsciiHexDigit)
                ? h
                : Convert.ToHexStringLower(SHA256.HashData(code.Assembly));
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dcms-code", hash)).FullName;
            var context = new AssemblyLoadContext("tenant");
            var found = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var package in code.Packages)
            {
                var loaded = context.LoadFromAssemblyPath(Write(directory, $"package{index++}.dll", package));
                found[loaded.GetName().Name!] = loaded;
            }
            // A package is found by name when nothing of the runtime's is: the runtime's wins, as before.
            context.Resolving += (_, name) => found.GetValueOrDefault(name.Name ?? "");
            var symbols = code.Pdb;
            if (symbols.Length > 0)
            {
                // Beside it, by its name: the runtime's stack traces read lines from it.
                Write(directory, "tenant.pdb", symbols);
            }
            return new Tenant(context.LoadFromAssemblyPath(Write(directory, "tenant.dll", code.Assembly)), symbols);
        }

        /// <summary>Written whole or not at all: another warm process of the same code may be writing it too.</summary>
        private static string Write(string directory, string name, byte[] bytes)
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                return path;
            }
            var partial = path + "." + Environment.ProcessId;
            File.WriteAllBytes(partial, bytes);
            try
            {
                File.Move(partial, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(partial);
            }
            return path;
        }

        public async Task<JsonObject> RunAsync(string type, JsonNode? input, JsonObject? context,
            Func<string, string, Task<string>> call, Action<string, string> log)
        {
            var runnable = Activator.CreateInstance(Assembly.GetType(type, throwOnError: true)!) as IRunnable
                ?? throw new InvalidOperationException($"{type} is not a Function<TIn, TOut>.");
            var result = await runnable.RunAsync(input, new Context(call, log, context));
            return new JsonObject { ["type"] = "done", ["ok"] = true, ["result"] = result };
        }

        public static JsonObject Failed(Exception e, Tenant? tenant)
        {
            var error = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
            // Out of the process's heap limit: a limit the run hit, not a bug to retry.
            var limit = error is OutOfMemoryException or InsufficientExecutionStackException;
            string described;
            try
            {
                described = limit && error is OutOfMemoryException
                    // Its heap limit (DOTNET_GCHeapHardLimit) is the run's heapMb.
                    ? $"The function used more than {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024)} MB of memory."
                    : Describe(error, tenant?.Assembly, tenant?._pdb ?? []);
            }
            catch (OutOfMemoryException)
            {
                // Describing allocates, and the heap can still be full: the report must not fail with it.
                described = limit ? "OutOfMemoryException" : error.GetType().Name;
            }
            return new JsonObject { ["type"] = "done", ["ok"] = false, ["error"] = described, ["limit"] = limit };
        }

        private readonly byte[] _pdb = pdb;

        /// <summary>
        /// The exception and the tenant's frames as <c>file:line</c>, from each frame's IL offset
        /// mapped through the PDB. Frames outside the tenant's code are left out: they would only show the SDK.
        /// </summary>
        internal static string Describe(Exception e, Assembly? tenant, byte[] pdb)
        {
            var text = new StringBuilder($"{e.GetType().Name}: {e.Message}");
            if (tenant is null || pdb.Length == 0) return text.ToString();
            try
            {
                using var provider = MetadataReaderProvider.FromPortablePdbImage(System.Collections.Immutable.ImmutableArray.Create(pdb));
                var reader = provider.GetMetadataReader();
                foreach (var frame in new System.Diagnostics.StackTrace(e).GetFrames())
                {
                    if (frame.GetMethod() is not { } method || method.Module.Assembly != tenant) continue;
                    var line = Line(reader, method.MetadataToken, frame.GetILOffset());
                    text.Append($"\n   at {Name(method)}{(line is { } at ? $" in {at.File}:line {at.Line}" : "")}");
                }
            }
            catch (BadImageFormatException)
            {
                // Not a portable PDB: the message alone.
            }
            return text.ToString();
        }

        private static (string File, int Line)? Line(MetadataReader pdb, int token, int ilOffset)
        {
            if (ilOffset < 0) return null;
            var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(token);
            (string, int)? best = null;
            foreach (var point in pdb.GetMethodDebugInformation(handle).GetSequencePoints())
            {
                if (point.IsHidden) continue;
                if (point.Offset > ilOffset) break;
                best = (pdb.GetString(pdb.GetDocument(point.Document).Name), point.StartLine);
            }
            return best;
        }

        /// <summary><c>OrderTotal.Run</c>, also for the state machine an async method compiles to (<c>&lt;Run&gt;d__4.MoveNext</c>).</summary>
        private static string Name(MethodBase method)
        {
            var type = method.DeclaringType;
            if (type is { Name: ['<', ..] name, DeclaringType: { } outer } && name.IndexOf('>') is > 1 and var end)
            {
                return $"{outer.Name}.{name[1..end]}";
            }
            return $"{type?.Name}.{method.Name}";
        }
    }

    /// <summary>Console.WriteLine in a function: a log line of the run, as on every runtime before.</summary>
    internal sealed class LogWriter(Host host, string level) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_line)
            {
                if (value == '\n')
                {
                    host.Log(level, _line.ToString().TrimEnd('\r'));
                    _line.Clear();
                }
                else
                {
                    _line.Append(value);
                }
            }
        }

        public override void Write(string? value)
        {
            foreach (var c in value ?? "") Write(c);
        }
    }

    /// <summary>A deployment's code (ADR 0041): its assembly, PDB and NuGet packages' assemblies.</summary>
    internal sealed record Code(byte[] Assembly, byte[] Pdb, IReadOnlyList<byte[]> Packages)
    {
        /// <summary>The bytes after a start line, in the order its <c>code</c> names their sizes (CodeParts).</summary>
        public static Code? Read(JsonObject parts, Input input)
        {
            byte[] Next(JsonNode? size) => size is JsonValue n && n.TryGetValue<int>(out var length) && length >= 0
                ? input.ReadBytes(length) ?? throw new EndOfStreamException("The code ended early.")
                : [];
            var assembly = Next(parts["assembly"]);
            var pdb = Next(parts["pdb"]);
            var packages = (parts["packages"] as JsonArray ?? []).Select(Next).ToList();
            return assembly.Length > 0 ? new Code(assembly, pdb, packages) : null;
        }

        /// <summary>The code given in the start itself, in base64: how the tests send it.</summary>
        public static Code? FromBase64(JsonObject start) =>
            start["assembly"]?.GetValue<string>() is { Length: > 0 } assembly
                ? new Code(Convert.FromBase64String(assembly),
                    start["pdb"]?.GetValue<string>() is { Length: > 0 } pdb ? Convert.FromBase64String(pdb) : [],
                    (start["packages"] as JsonArray ?? []).Select(p => Convert.FromBase64String(p!.GetValue<string>())).ToList())
                : null;
    }

    /// <summary>stdin as lines and raw bytes, read on the main thread (see <see cref="Host.Serve"/>).</summary>
    internal sealed class Input(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;

        public string? ReadLine()
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = stream.Read(_buffer);
                    if (_end == 0) return line.Length > 0 ? Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length) : null;
                }
                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                var stop = newline < 0 ? _end : newline;
                line.Write(_buffer, _start, stop - _start);
                _start = newline < 0 ? _end : newline + 1;
                if (newline >= 0) return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
        }

        public byte[]? ReadBytes(int count)
        {
            var bytes = new byte[count];
            var filled = Math.Min(count, _end - _start);
            Array.Copy(_buffer, _start, bytes, 0, filled);
            _start += filled;
            while (filled < count)
            {
                var read = stream.Read(bytes, filled, count - filled);
                if (read == 0) return null;
                filled += read;
            }
            return bytes;
        }
    }
}
