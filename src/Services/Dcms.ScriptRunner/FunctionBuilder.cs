using System.Diagnostics;
using Dcms.Functions.Sandbox;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Dcms.ScriptRunner;

/// <param name="Files">The repository's files by path, relative to its root.</param>
/// <param name="SdkTypes">
/// The generated <c>@dcms/functions</c> declarations for the instance's environment, a TypeScript
/// module of <c>export declare …</c>: what the code is checked against.
/// </param>
/// <param name="SdkCSharp">The generated C# half of the SDK (Sdk.g.cs), for a repository's <c>.cs</c> files (ADR 0030).</param>
/// <param name="Packages">The npm packages <c>package-lock.json</c> locks (ADR 0031), fetched and checked by admin-api.</param>
/// <param name="Sandbox">The tenant environment's sandbox (ADR 0041), where the describe pass imports each TypeScript function.</param>
public sealed record BuildRequest(Dictionary<string, string> Files, string SdkTypes, string? SdkCSharp = null, List<PackageArchive>? Packages = null,
    string? Sandbox = null);

public sealed record BuildDiagnostic(string Message, string? File = null, int? Line = null, int? Column = null, string? Code = null);

/// <param name="Definition">What <c>defineFunction</c> was given, less the handler: triggers, access, uses, limits.</param>
/// <param name="Bundle">deno-ts: the bundle. dotnet: empty; the code is the build's <see cref="BuildResult.Assembly"/>.</param>
/// <param name="Runtime"><c>deno-ts</c> or <c>dotnet</c>.</param>
/// <param name="File">Where it is defined, for problems found in its definition.</param>
/// <param name="Class">dotnet: the class to run, by its full name.</param>
/// <param name="SourceMap">deno-ts: the bundle's source map (no sources), to map a stack frame back to the repository.</param>
/// <param name="Input">What it takes, as JSON Schema; <c>{}</c> or null when its type says nothing narrower than any JSON.</param>
/// <param name="Output">What it returns, likewise.</param>
public sealed record BuiltFunction(string Name, string Bundle, JsonNode? Definition,
    string Runtime = FunctionBuilder.TypeScript, string? File = null, string? Class = null, string? SourceMap = null,
    JsonNode? Input = null, JsonNode? Output = null);

/// <param name="Assembly">The repository's C# compiled, base64: one assembly every C# function of the build runs from.</param>
/// <param name="Pdb">Its portable PDB, base64: a function's errors name their file and line with it.</param>
/// <param name="Packages">C#: the NuGet packages' assemblies the function's assembly references, by file name, base64 (ADR 0031).</param>
public sealed record BuildResult(bool Ok, IReadOnlyList<BuildDiagnostic> Diagnostics, IReadOnlyList<BuiltFunction> Functions,
    string? Assembly = null, string? Pdb = null, Dictionary<string, string>? Packages = null)
{
    public static BuildResult Failed(params BuildDiagnostic[] diagnostics) => new(false, diagnostics, []);
}

/// <summary>
/// Turns a Functions repository into one bundle per function (ADR 0029): type-checked against
/// the environment's SDK by <c>deno check</c>, bundled by esbuild with <c>@dcms/functions</c>
/// replaced by the static runtime, then each bundle imported once in the sandbox to read its
/// definition.
///
/// <para>Neither the checker nor the bundler runs the tenant's code, but both read files, and a
/// module specifier is a path. So a function may import only its repository's own files and
/// <c>@dcms/functions</c>: specifiers are checked before either tool starts, and esbuild's
/// metafile is checked after, so a file outside the build directory never ends up in a bundle.
/// This host holds nothing secret to begin with; these checks keep it that way for its files too.</para>
/// </summary>
public sealed partial class FunctionBuilder(IOptions<ScriptRunnerOptions> options, FunctionSession sessions, ILogger<FunctionBuilder> logger)
{
    public const string FunctionsDirectory = "functions";
    public const string SdkModule = "@dcms/functions";
    public const string TypeScript = "deno-ts";
    public const string Dotnet = "dotnet";

    private readonly ScriptRunnerOptions _o = options.Value;

    // Builds are rare and the type checker is the largest thing this host runs: one at a time.
    private readonly SemaphoreSlim _gate = new(1);

    [GeneratedRegex(@"^(?:[A-Za-z0-9_][A-Za-z0-9_\-.]*/){0,9}[A-Za-z0-9_][A-Za-z0-9_\-.]*$")]
    private static partial Regex SafePath();

    /// <summary>A function's name, which is its path under <c>/api/{app}/fn/</c>: up to four folders deep, 64 characters in all.</summary>
    [GeneratedRegex(@"^(?=.{1,64}$)[a-z][a-z0-9-]*(?:/[a-z][a-z0-9-]*){0,3}$")]
    public static partial Regex FunctionName();

    // Static imports and re-exports, side-effect imports, and dynamic imports of a literal.
    [GeneratedRegex("""(?:\b(?:import|export)\s[^'"`;]*?\bfrom\s*|\bimport\s*\(?\s*)(['"])(?<spec>[^'"\n]+)\1""")]
    private static partial Regex ImportSpecifier();

    [GeneratedRegex(@"\brequire\s*\(")]
    private static partial Regex Require();

    [GeneratedRegex(@"(?<code>TS\d+) \[ERROR\]: (?<msg>[^\n]*)(?:(?!TS\d+ \[ERROR\]).)*?\bat (?<file>file:///\S+?):(?<line>\d+):(?<col>\d+)", RegexOptions.Singleline)]
    private static partial Regex DenoDiagnostic();

    [GeneratedRegex(@"\[ERROR\] (?<msg>[^\n]+)\n\s*\n\s*(?<file>[^\s:]+):(?<line>\d+):(?<col>\d+):")]
    private static partial Regex EsbuildDiagnostic();

    [GeneratedRegex("^Could not resolve \"([^\"]+)\"")]
    private static partial Regex NodeImport();

    /// <summary>The package a file under node_modules belongs to, the innermost one.</summary>
    private static string PackageOfFile(string file)
    {
        var after = file[(file.LastIndexOf("node_modules/", StringComparison.Ordinal) + "node_modules/".Length)..];
        return PackageArchives.PackageOf(after) ?? after;
    }

    /// <summary>
    /// A repository may mix languages (ADR 0030): its TypeScript and its C# build side by side and
    /// one build holds both, as long as no two functions share a name.
    /// </summary>
    public async Task<BuildResult> BuildAsync(BuildRequest request, CancellationToken ct)
    {
        if (Validate(request) is { } refused)
        {
            return refused;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var ts = await BuildTypeScriptAsync(request, ct);
            var cs = request.Files.Keys.Any(IsCSharp) ? await BuildCSharpAsync(request, ct) : null;
            var diagnostics = ts.Diagnostics.Concat(cs?.Diagnostics ?? []).ToList();
            var functions = ts.Functions.Concat(cs?.Functions ?? []).ToList();
            foreach (var twice in functions.GroupBy(f => f.Name).Where(g => g.Count() > 1))
            {
                diagnostics.Add(new BuildDiagnostic(
                    $"Two functions are called '{twice.Key}': {string.Join(" and ", twice.Select(f => f.File))}.", twice.Last().File));
            }
            if (diagnostics.Count == 0 && functions.Count == 0)
            {
                diagnostics.Add(new BuildDiagnostic(
                    $"There are no functions: each is a file in {FunctionsDirectory}/, such as {FunctionsDirectory}/hello.ts, or a C# class marked [Function(\"name\")]."));
            }
            return diagnostics.Count > 0
                ? new BuildResult(false, diagnostics, [])
                : new BuildResult(true, [], functions, cs?.Assembly, cs?.Pdb, cs?.Packages);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.Ordinal);

    /// <summary>The curated BCL dcms-csc compiles against (its refs/CuratedAssemblies.txt); null when it is not beside it.</summary>
    private HashSet<string>? Framework()
    {
        var list = Path.Combine(Path.GetDirectoryName(_o.CSharpCompilerPath) ?? "", "refs", "CuratedAssemblies.txt");
        return File.Exists(list)
            ? File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
    }

    /// <summary>
    /// The repository's C#, compiled by dcms-csc (ADR 0030) under the same confinement as Deno:
    /// Roslyn reads no file but the request and runs none of the tenant's code, but a crafted
    /// source can still cost it memory and time, which the limits below bound.
    /// </summary>
    private async Task<BuildResult> BuildCSharpAsync(BuildRequest request, CancellationToken ct)
    {
        var (libraries, unusable) = PackageArchives.Libraries(request.Packages ?? [], _o.MaxPackageAssemblyBytes, Framework());
        if (unusable.Count > 0)
        {
            return BuildResult.Failed(unusable.Select(p => new BuildDiagnostic(p, "packages.lock.json")).ToArray());
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_o.BuildTimeoutMs);
        using var process = Confined.Start(_o.DotnetPath, [_o.CSharpCompilerPath],
            _o.CSharpDataLimitMegabytes * 1024L * 1024,
            new Dictionary<string, string>
            {
                // The GC's own ceiling, under the kernel's: it collects harder instead of being killed.
                ["DOTNET_GCHeapHardLimit"] = $"0x{(_o.CSharpDataLimitMegabytes - 256L) * 1024 * 1024:x}",
                ["DOTNET_gcServer"] = "0",
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            });
        var overflowed = false;
        var stdout = Confined.ReadBoundedAsync(process.StandardOutput, 3 * _o.MaxBundleChars, () =>
        {
            overflowed = true;
            Confined.Kill(process);
        });
        _ = Confined.ReadBoundedAsync(process.StandardError, 4_000, onOverflow: null);
        try
        {
            await process.StandardInput.WriteAsync(new JsonObject
            {
                ["files"] = new JsonObject(request.Files.Where(f => IsCSharp(f.Key))
                    .Select(f => KeyValuePair.Create<string, JsonNode?>(f.Key, f.Value))),
                ["sdk"] = request.SdkCSharp ?? "",
                ["packages"] = new JsonArray(libraries.Select(l => (JsonNode)new JsonObject
                {
                    ["package"] = l.Package, ["name"] = l.Name, ["data"] = Convert.ToBase64String(l.Bytes),
                }).ToArray()),
            }.ToJsonString().AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Confined.Kill(process);
            return TooSlow();
        }
        catch (IOException)
        {
            // It ended before reading its input: its exit code says why, below.
        }
        var output = await stdout;
        if (overflowed)
        {
            return BuildResult.Failed(new BuildDiagnostic($"The compiled C# is at most {_o.MaxBundleChars:N0} characters."));
        }
        var result = process.ExitCode == 0 ? JsonNode.Parse(output) as JsonObject : null;
        if (result is null)
        {
            // The exit code only: its stderr can quote the code it was compiling.
            logger.LogWarning("dcms-csc exited with {ExitCode}", process.ExitCode);
            return BuildResult.Failed(new BuildDiagnostic(process.ExitCode is 134 or 137 || output.Length == 0
                ? "Compiling the C# ran out of memory or failed; try again, and if it keeps failing, split up the largest files."
                : "Compiling the C# failed."));
        }
        var diagnostics = (result["diagnostics"] as JsonArray ?? [])
            .Select(d => new BuildDiagnostic(
                d?["message"]?.GetValue<string>() ?? "",
                d?["file"]?.GetValue<string>() is { } file && InRepository(file) ? file : null,
                d?["line"]?.GetValue<int>(), d?["column"]?.GetValue<int>(), d?["code"]?.GetValue<string>()))
            .ToList();
        if (diagnostics.Count > 0 || result["ok"]?.GetValue<bool>() != true)
        {
            return new BuildResult(false, diagnostics.Count > 0 ? diagnostics : [new BuildDiagnostic("Compiling the C# failed.")], []);
        }
        var assembly = result["assembly"]?.GetValue<string>();
        var pdb = result["pdb"]?.GetValue<string>();
        if ((assembly?.Length ?? 0) + (pdb?.Length ?? 0) > _o.MaxBundleChars)
        {
            return BuildResult.Failed(new BuildDiagnostic($"The compiled C# is at most {_o.MaxBundleChars:N0} characters."));
        }
        var functions = (result["functions"] as JsonArray ?? [])
            .Select(f => new BuiltFunction(f!["name"]!.GetValue<string>(), "", f["definition"]?.DeepClone(), Dotnet,
                f["file"]?.GetValue<string>(), f["class"]?.GetValue<string>(),
                Input: f["input"]?.DeepClone(), Output: f["output"]?.DeepClone()))
            .ToList();
        try
        {
            var (ready, packages) = await ReadyToRunAsync(Convert.FromBase64String(assembly!), libraries, deadline.Token);
            return new BuildResult(true, [], functions,
                ready.Length + (pdb?.Length ?? 0) <= _o.MaxBundleChars ? ready : assembly, pdb, packages);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TooSlow();
        }

        BuildResult TooSlow() => BuildResult.Failed(new BuildDiagnostic($"Compiling the C# took longer than {_o.BuildTimeoutMs / 1000} s."));
    }

    /// <summary>
    /// The deployment's assemblies compiled ahead of time by crossgen2 for the sandbox's runtime (ADR
    /// 0041): its first call runs native code instead of JIT-compiling every method it reaches. They
    /// keep their IL and metadata, and the runtime falls back to the JIT where the native code does
    /// not fit, so an assembly crossgen2 cannot compile (or a package that already is) stays as it was.
    /// crossgen2 reads IL and runs none of it; it is confined like dcms-csc.
    /// </summary>
    private async Task<(string Assembly, Dictionary<string, string>? Packages)> ReadyToRunAsync(
        byte[] assembly, List<(string Package, string Name, byte[] Bytes)> libraries, CancellationToken ct)
    {
        var compiled = new byte[libraries.Count + 1][];
        compiled[0] = assembly;
        for (var i = 0; i < libraries.Count; i++) compiled[i + 1] = libraries[i].Bytes;
        if (File.Exists(_o.Crossgen2Path))
        {
            var root = Directory.CreateTempSubdirectory("r2r-");
            try
            {
                var inputs = Directory.CreateDirectory(Path.Combine(root.FullName, "in")).FullName;
                var outputs = Directory.CreateDirectory(Path.Combine(root.FullName, "out")).FullName;
                var paths = compiled.Select((bytes, i) => Path.Combine(inputs, i == 0 ? "tenant.dll" : $"package{i}.dll")).ToArray();
                for (var i = 0; i < paths.Length; i++) await File.WriteAllBytesAsync(paths[i], compiled[i], ct);
                var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                for (var i = 0; i < paths.Length; i++)
                {
                    var output = Path.Combine(outputs, Path.GetFileName(paths[i]));
                    var args = new List<string>
                    {
                        paths[i], "-o", output, "--targetos:linux", "--targetarch:x64", "-O",
                        "-r", Path.Combine(framework, "*.dll"), "-r", Path.Combine(AppContext.BaseDirectory, "Dcms.Functions.dll"),
                    };
                    args.AddRange(paths.Where((_, j) => j != i).SelectMany(other => new[] { "-r", other }));
                    var (exit, text, _) = await RunAsync(_o.Crossgen2Path, args, _o.CSharpDataLimitMegabytes, root.FullName, null, ct);
                    if (exit == 0 && File.Exists(output))
                    {
                        compiled[i] = await File.ReadAllBytesAsync(output, ct);
                    }
                    else
                    {
                        // Not a build failure: the IL runs as it is, only slower to start. A fault of this
                        // host, not the tenant's (packages that are not IL are refused before), so a warning.
                        // The first line only; the rest can quote code.
                        logger.LogWarning("crossgen2 left {Assembly} as IL ({Exit}): {Reason}",
                            i == 0 ? "the deployment" : libraries[i - 1].Name, exit, text.Trim().Split('\n')[0]);
                    }
                }
            }
            finally
            {
                try { root.Delete(recursive: true); } catch (IOException) { /* a temp directory */ }
            }
        }
        return (Convert.ToBase64String(compiled[0]),
            libraries.Count > 0 ? libraries.Select((l, i) => (l.Name, Bytes: compiled[i + 1]))
                .ToDictionary(l => l.Name, l => Convert.ToBase64String(l.Bytes), StringComparer.OrdinalIgnoreCase) : null);
    }

    /// <summary>The repository's TypeScript; nothing at all when it has no <c>functions/*.ts</c>.</summary>
    private async Task<BuildResult> BuildTypeScriptAsync(BuildRequest request, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("fn-build-");
        try
        {
            var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var diagnostics = new List<BuildDiagnostic>();
            var packages = (request.Packages ?? []).Where(p => !p.IsNuGet).ToList();
            var dependencies = packages.Count > 0 ? Dependencies(request.Files) : [];
            if (packages.Count > 0 && request.Files.Keys.Any(p => p.EndsWith(".ts", StringComparison.Ordinal))
                && await PackageArchives.UnpackAsync(root.FullName, packages, _o.MaxPackageUnpackedBytes, _o.MaxPackageFiles, ct) is { } unpacked)
            {
                return BuildResult.Failed(new BuildDiagnostic(unpacked, "package-lock.json"));
            }
            foreach (var (path, content) in request.Files)
            {
                if (!(path.EndsWith(".ts", StringComparison.Ordinal) || path.EndsWith(".js", StringComparison.Ordinal)))
                {
                    continue;
                }
                diagnostics.AddRange(CheckImports(root.FullName, path, content, dependencies));
                var full = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, content, ct);

                // Every .ts under functions/ is a function, its path there its name and its HTTP path:
                // functions/orders/total.ts is "orders/total", /api/{app}/fn/orders/total.
                if (path.StartsWith(FunctionsDirectory + "/", StringComparison.Ordinal) && path.EndsWith(".ts", StringComparison.Ordinal)
                    && !path.EndsWith(".d.ts", StringComparison.Ordinal))
                {
                    var name = path[(FunctionsDirectory.Length + 1)..^3];
                    if (FunctionName().IsMatch(name))
                    {
                        entries[name] = path;
                    }
                    else
                    {
                        diagnostics.Add(new BuildDiagnostic(
                            "A function's path under functions/ is its name: lowercase letters, digits and dashes, starting with a letter, "
                            + "in at most four folders and 64 characters. Shared code goes outside functions/, in lib/ for example.", path));
                    }
                }
            }
            if (diagnostics.Count == 0 && entries.Count == 0)
            {
                return new BuildResult(true, [], []);
            }
            if (diagnostics.Count > 0)
            {
                return new BuildResult(false, diagnostics, []);
            }

            var sdk = Path.Combine(root.FullName, ".dcms");
            Directory.CreateDirectory(sdk);
            await File.WriteAllTextAsync(Path.Combine(sdk, "functions.ts"), request.SdkTypes, ct);
            File.Copy(_o.RuntimePath, Path.Combine(sdk, "runtime.js"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "deno.json"), new JsonObject
            {
                ["imports"] = new JsonObject { [SdkModule] = "./.dcms/functions.ts" },
                // What a function has at run time: the language and the web's worker APIs (fetch,
                // crypto, URL, streams…), no DOM and no Deno, which the harness removes.
                ["compilerOptions"] = new JsonObject { ["strict"] = true, ["lib"] = new JsonArray("esnext", "webworker") },
                // Packages resolve from the node_modules the archives were unpacked into, never a download.
                ["nodeModulesDir"] = packages.Count > 0 ? "manual" : "none",
            }.ToJsonString(), ct);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_o.BuildTimeoutMs);
            try
            {
                foreach (var entry in entries.Values)
                {
                    diagnostics.AddRange(await ContainAsync(root.FullName, entry, packages.Count > 0, deadline.Token));
                }
                if (diagnostics.Count > 0)
                {
                    return new BuildResult(false, diagnostics, []);
                }
                var check = await CheckAsync(root.FullName, entries.Values, packages.Count > 0, deadline.Token);
                if (check.Count > 0)
                {
                    return new BuildResult(false, check, []);
                }

                var schemas = await SchemasAsync(root.FullName, entries, deadline.Token);
                var functions = new List<BuiltFunction>();
                foreach (var (name, entry) in entries)
                {
                    var (bundle, map, problems) = await BundleAsync(root.FullName, name, entry, deadline.Token);
                    if (bundle is null)
                    {
                        diagnostics.AddRange(problems);
                        continue;
                    }
                    // Code outside the handler runs on import: in the tenant's own sandbox, never here.
                    var (definition, error) = await sessions.DescribeAsync(request.Sandbox ?? "", bundle, TimeSpan.FromSeconds(5), deadline.Token);
                    if (error is not null)
                    {
                        diagnostics.Add(new BuildDiagnostic(error, entry));
                        continue;
                    }
                    functions.Add(new BuiltFunction(name, bundle, definition, TypeScript, entry, SourceMap: map,
                        Input: schemas?[name]?["input"]?.DeepClone(), Output: schemas?[name]?["output"]?.DeepClone()));
                }
                return diagnostics.Count > 0 ? new BuildResult(false, diagnostics, []) : new BuildResult(true, [], functions);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return BuildResult.Failed(new BuildDiagnostic($"The build took longer than {_o.BuildTimeoutMs / 1000} s."));
            }
        }
        finally
        {
            try
            {
                root.Delete(recursive: true);
            }
            catch (IOException e)
            {
                logger.LogWarning(e, "Could not delete {Build}", root.FullName);
            }
        }
    }

    private BuildResult? Validate(BuildRequest request)
    {
        if (request.Files is null || request.Files.Count == 0)
        {
            return BuildResult.Failed(new BuildDiagnostic("The repository is empty."));
        }
        if (request.Files.Count > _o.MaxBuildFiles)
        {
            return BuildResult.Failed(new BuildDiagnostic($"A build takes at most {_o.MaxBuildFiles:N0} files."));
        }
        // The C# SDK is not counted: dcms-csc compiles only the part the repository declares.
        if (request.Files.Sum(f => (long)f.Value.Length) + (request.SdkTypes?.Length ?? 0) > _o.MaxBuildBytes)
        {
            return BuildResult.Failed(new BuildDiagnostic($"A build takes at most {_o.MaxBuildBytes / (1024 * 1024)} MB of code."));
        }
        var unsafePaths = request.Files.Keys.Where(p => p.Length > 200 || !SafePath().IsMatch(p) || p.Split('/').Any(s => s.StartsWith('.'))).ToList();
        return unsafePaths.Count > 0
            ? BuildResult.Failed(unsafePaths.Select(p => new BuildDiagnostic(
                "A path may hold letters, digits, '-', '_' and '.', in at most ten folders, none of them hidden.", p)).ToArray())
            : null;
    }

    /// <summary>Every specifier must be <c>@dcms/functions</c> or a relative path that stays inside the repository.</summary>
    private static IEnumerable<BuildDiagnostic> CheckImports(string root, string path, string content, HashSet<string> dependencies)
    {
        var directory = Path.GetDirectoryName(Path.Combine(root, path))!;
        // esbuild bundles require() calls, which Deno's module graph (ContainAsync) does not list.
        foreach (Match match in Require().Matches(content))
        {
            yield return new BuildDiagnostic("require() is not available: use import.", path, content.AsSpan(0, match.Index).Count('\n') + 1);
        }
        foreach (Match match in ImportSpecifier().Matches(content))
        {
            var spec = match.Groups["spec"].Value;
            if (spec == SdkModule)
            {
                continue;
            }
            var relative = spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal);
            if (relative && Path.GetFullPath(Path.Combine(directory, spec)).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }
            // A package package.json depends on, or a file of one: `zod`, `date-fns/format` (ADR 0031).
            if (!relative && PackageArchives.PackageOf(spec) is { } package && dependencies.Contains(package))
            {
                continue;
            }
            var line = content.AsSpan(0, match.Index).Count('\n') + 1;
            yield return new BuildDiagnostic(relative
                    ? $"'{spec}' is outside the repository."
                    : IsNodeBuiltin(spec)
                        ? $"'{spec}' is part of Node.js, which a function does not have: use the web's APIs (fetch, crypto, URL…) or the SDK."
                        : PackageArchives.PackageOf(spec) is { } missing
                            ? $"'{spec}' cannot be imported: add \"{missing}\" to package.json's dependencies, or in the editor's Packages."
                            : $"'{spec}' cannot be imported: a function imports only \"{SdkModule}\", the packages package.json depends on, and its repository's own files (./…).",
                path, line);
        }
    }

    /// <summary>
    /// Deno's own module graph of one entry must stay inside the build directory. The specifier
    /// check above reads import statements; TypeScript reaches files other ways too —
    /// <c>/// &lt;reference path&gt;</c>, <c>@ts-types</c> pragmas — and <c>deno check</c> follows
    /// them and quotes what it cannot parse. So the graph Deno resolves is the authority, and
    /// nothing is type-checked until every module in it is the repository's or the SDK's.
    /// </summary>
    private async Task<List<BuildDiagnostic>> ContainAsync(string root, string entry, bool packages, CancellationToken ct)
    {
        var cache = Directory.CreateTempSubdirectory("deno-");
        try
        {
            var (exit, _, output) = await RunAsync(_o.DenoPath,
                ["info", "--json", "--no-remote", .. Npm(packages), "--no-lock", "--config", "deno.json", entry],
                _o.BuildDataLimitMegabytes, root, new Dictionary<string, string> { ["DENO_DIR"] = cache.FullName }, ct);
            var prefix = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri;
            JsonDocument graph;
            try
            {
                graph = JsonDocument.Parse(output.TrimEnd());
            }
            catch (JsonException)
            {
                // Its error text could quote whatever it failed on: none of it is passed on.
                return [new BuildDiagnostic($"The function's imports could not be resolved (exit {exit}).", entry)];
            }
            using (graph)
            {
                var problems = new List<BuildDiagnostic>();
                foreach (var module in graph.RootElement.GetProperty("modules").EnumerateArray())
                {
                    if (!module.TryGetProperty("dependencies", out var dependencies)
                        || module.GetProperty("specifier").GetString() is not { } from || !from.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    foreach (var dependency in dependencies.EnumerateArray())
                    {
                        foreach (var kind in (string[])["code", "type"])
                        {
                            if (dependency.TryGetProperty(kind, out var resolved)
                                && resolved.TryGetProperty("specifier", out var to)
                                && !(to.GetString() ?? "").StartsWith(prefix, StringComparison.Ordinal)
                                // A package's Node.js built-in is not a file; esbuild decides whether it is reached (BundleAsync).
                                && !(packages && IsNodeBuiltin(to.GetString()) && from.StartsWith(prefix + "node_modules/", StringComparison.Ordinal)))
                            {
                                var line = resolved.TryGetProperty("span", out var span) ? span.GetProperty("start").GetProperty("line").GetInt32() + 1 : (int?)null;
                                problems.Add(new BuildDiagnostic(
                                    $"'{dependency.GetProperty("specifier").GetString()}' is outside the repository: a function reaches only \"{SdkModule}\" and its repository's own files.",
                                    from[prefix.Length..], line));
                            }
                        }
                    }
                }
                // Anything listed at all must be the repository's: a dependency kind not read above still shows here.
                var outside = graph.RootElement.GetProperty("modules").EnumerateArray()
                    .Select(m => m.GetProperty("specifier").GetString() ?? "")
                    .Any(specifier => !specifier.StartsWith(prefix, StringComparison.Ordinal) && !(packages && IsNodeBuiltin(specifier)));
                if (outside && problems.Count == 0)
                {
                    problems.Add(new BuildDiagnostic("The function reaches a file outside the repository.", entry));
                }
                return problems;
            }
        }
        finally
        {
            try
            {
                cache.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A temp directory; the next deploy of this host clears it.
            }
        }
    }

    /// <summary>
    /// Each function's input and output types as JSON Schema, read by the TypeScript compiler
    /// (type-schemas.js), which reads the code and never runs it. Null when that fails: the
    /// functions are then described as taking and returning any JSON, as they were before.
    /// </summary>
    private async Task<JsonObject?> SchemasAsync(string root, IReadOnlyDictionary<string, string> entries, CancellationToken ct)
    {
        var cache = Directory.CreateTempSubdirectory("deno-");
        int exit;
        string output, stdout;
        try
        {
            (exit, output, stdout) = await RunAsync(_o.DenoPath,
                ["run", "--no-prompt", "--no-remote", "--no-npm", "--no-config", "--no-lock",
                 $"--allow-read={root},{_o.TypeScriptPath}", $"--v8-flags=--max-old-space-size={_o.BuildHeapMegabytes}",
                 _o.TypeSchemasPath, _o.TypeScriptPath, root, .. entries.Select(e => $"{e.Key}={e.Value}")],
                _o.BuildDataLimitMegabytes, root, new Dictionary<string, string> { ["DENO_DIR"] = cache.FullName }, ct, maxOutputChars: 4_000_000);
        }
        finally
        {
            try
            {
                cache.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A temp directory; the next deploy of this host clears it.
            }
        }
        if (exit == 0)
        {
            try
            {
                return JsonNode.Parse(stdout) as JsonObject;
            }
            catch (JsonException)
            {
            }
        }
        logger.LogWarning("Reading the functions' types failed (exit {Exit}): {Output}", exit, output.Length > 2000 ? output[..2000] : output);
        return null;
    }

    private async Task<List<BuildDiagnostic>> CheckAsync(string root, IEnumerable<string> entries, bool packages, CancellationToken ct)
    {
        var cache = Directory.CreateTempSubdirectory("deno-");
        try
        {
            var (exit, output, _) = await RunAsync(_o.DenoPath,
                ["check", "--no-remote", .. Npm(packages), "--no-lock", "--config", "deno.json",
                 $"--v8-flags=--max-old-space-size={_o.BuildHeapMegabytes}", .. entries],
                _o.BuildDataLimitMegabytes, root, new Dictionary<string, string> { ["DENO_DIR"] = cache.FullName }, ct);
            if (exit == 0)
            {
                return [];
            }
            var prefix = new Uri(root + Path.DirectorySeparatorChar).AbsoluteUri;
            var found = DenoDiagnostic().Matches(output).Select(m => new BuildDiagnostic(
                m.Groups["msg"].Value.Trim(),
                m.Groups["file"].Value.Replace(prefix, "", StringComparison.Ordinal),
                int.Parse(m.Groups["line"].Value),
                int.Parse(m.Groups["col"].Value),
                m.Groups["code"].Value)).ToList();
            // Only what was parsed, in the repository's own files: raw tool output is never passed on.
            found.RemoveAll(d => !InRepository(d.File));
            return found.Count > 0 ? found : [new BuildDiagnostic($"The type check failed (exit {exit}).")];
        }
        finally
        {
            try
            {
                cache.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A temp directory; the next deploy of this host clears it.
            }
        }
    }

    private async Task<(string? Bundle, string? Map, List<BuildDiagnostic> Problems)> BundleAsync(string root, string name, string entry, CancellationToken ct)
    {
        var outFile = $".out/{name}.js";
        var metaFile = $".out/{name}.meta.json";
        var (exit, output, _) = await RunAsync(_o.EsbuildPath,
            // A package's worker or browser build, ES module first: what runs without Node.js (ADR 0031).
            [entry, "--bundle", "--format=esm", "--platform=neutral", "--target=es2022", "--charset=utf8",
             "--main-fields=module,main", "--conditions=worker,browser,import",
             "--legal-comments=none", "--log-level=error", $"--alias:{SdkModule}=./.dcms/runtime.js",
             "--sourcemap=external", "--sources-content=false",
             $"--outfile={outFile}", $"--metafile={metaFile}"],
            1_024, root, null, ct);
        if (exit != 0)
        {
            var found = EsbuildDiagnostic().Matches(output).Select(m => new BuildDiagnostic(
                m.Groups["msg"].Value.Trim(), m.Groups["file"].Value,
                int.Parse(m.Groups["line"].Value), int.Parse(m.Groups["col"].Value))).ToList();
            // A package that reaches Node.js: said once per package, naming what it needs.
            var needsNode = found
                .Select(d => (d.File, Module: NodeImport().Match(d.Message)))
                .Where(x => x.Module.Success && x.File is not null && x.File.StartsWith("node_modules/", StringComparison.Ordinal) && IsNodeBuiltin(x.Module.Groups[1].Value))
                .GroupBy(x => PackageOfFile(x.File!))
                .Select(g => new BuildDiagnostic(
                    $"The package \"{g.Key}\" needs Node.js ({string.Join(", ", g.Select(x => x.Module.Groups[1].Value.Replace("node:", "")).Distinct().Order())}), "
                    + "which a function does not have. Use a package that works in browsers or workers, or the SDK.", "package.json"))
                .ToList();
            // Only the repository's own files, and what was made of a package's above: raw tool output about
            // a package's insides helps nobody.
            found.RemoveAll(d => !InRepository(d.File) || d.File!.StartsWith("node_modules/", StringComparison.Ordinal));
            found.AddRange(needsNode);
            return (null, null, found.Count > 0 ? found : [new BuildDiagnostic($"Bundling failed (exit {exit}).", entry)]);
        }

        using var meta = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, metaFile), ct));
        var outside = meta.RootElement.GetProperty("inputs").EnumerateObject()
            .Select(input => input.Name)
            .Where(input => !Path.GetFullPath(Path.Combine(root, input)).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToList();
        if (outside.Count > 0)
        {
            return (null, null, [new BuildDiagnostic("The function reaches a file outside the repository.", entry)]);
        }
        var bundle = await File.ReadAllTextAsync(Path.Combine(root, outFile), ct);
        var map = await File.ReadAllTextAsync(Path.Combine(root, outFile + ".map"), ct);
        return bundle.Length + map.Length > _o.MaxBundleChars
            ? (null, null, [new BuildDiagnostic($"Bundled, the function is {bundle.Length + map.Length:N0} characters; at most {_o.MaxBundleChars:N0}.", entry)])
            : (bundle, map, []);
    }

    private static async Task<(int Exit, string Output, string Stdout)> RunAsync(string program, IEnumerable<string> args, int dataLimitMegabytes,
        string root, IReadOnlyDictionary<string, string>? environment, CancellationToken ct, int maxOutputChars = 64_000)
    {
        using var process = Confined.Start(program, args, dataLimitMegabytes * 1024L * 1024, environment, root);
        process.StandardInput.Close();
        var stdout = Confined.ReadBoundedAsync(process.StandardOutput, maxOutputChars, onOverflow: null);
        var stderr = Confined.ReadBoundedAsync(process.StandardError, 64_000, onOverflow: null);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        finally
        {
            if (!process.HasExited)
            {
                Confined.Kill(process);
            }
        }
        var output = await stdout;
        return (process.ExitCode, output + "\n" + (await stderr), output);
    }

    /// <summary>A diagnostic may be passed on only if it is about the repository's own files: one about any other file can quote it.</summary>
    /// <summary>package.json's <c>dependencies</c>: the packages a function may import by name.</summary>
    private static HashSet<string> Dependencies(Dictionary<string, string> files)
    {
        try
        {
            return files.TryGetValue("package.json", out var text) && JsonNode.Parse(text)?["dependencies"] is JsonObject declared
                ? declared.Select(d => d.Key).ToHashSet(StringComparer.Ordinal)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string[] Npm(bool packages) => packages ? [] : ["--no-npm"];

    private static readonly HashSet<string> NodeBuiltins = new(StringComparer.Ordinal)
    {
        "assert", "async_hooks", "buffer", "child_process", "cluster", "console", "constants", "crypto", "dgram", "diagnostics_channel",
        "dns", "domain", "events", "fs", "http", "http2", "https", "inspector", "module", "net", "os", "path", "perf_hooks", "process",
        "punycode", "querystring", "readline", "repl", "stream", "string_decoder", "sys", "timers", "tls", "trace_events", "tty", "url",
        "util", "v8", "vm", "wasi", "worker_threads", "zlib",
    };

    /// <summary><c>node:fs</c>, or a bare <c>fs</c>, <c>fs/promises</c>: Node.js, not a package.</summary>
    private static bool IsNodeBuiltin(string? specifier) =>
        specifier is not null && (specifier.StartsWith("node:", StringComparison.Ordinal) || NodeBuiltins.Contains(specifier.Split('/')[0]));

    private static bool InRepository(string? file) =>
        file is not null && SafePath().IsMatch(file) && !file.Split('/').Any(s => s.StartsWith('.'));
}
