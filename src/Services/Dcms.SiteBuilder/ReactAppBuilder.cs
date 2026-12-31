using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Shared.Contracts.Sandbox;
using Dcms.Shared.Contracts.Sites;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Storage;
using Dcms.Shared.Storage.Packages;

namespace Dcms.SiteBuilder;

public sealed record BuiltArtifact(string RelativePath, string LocalPath, string ContentType);

/// <summary>
/// Mode B (generated React app): the site definition is a file map
/// ({ "files": { path: content } }) that is a complete, self-contained front-end
/// project — including its own package.json and lockfile. Because the project is
/// untrusted (any tenant can push one), the build is treated as hostile code and
/// runs in an <b>isolated sandbox</b>, not in the builder service process:
///
/// <list type="bullet">
///   <item>The install and build run inside ephemeral containers that sandbox-runner
///     launches (<see cref="SandboxRunnerClient"/>; SR3) — on gVisor where the host has it — with a
///     scrubbed environment (no platform secrets), dropped capabilities,
///     no-new-privileges, a read-only rootfs, and hard cpu/memory/pids limits.</item>
///   <item><b>Install</b> runs with <c>--ignore-scripts</c>, so no package
///     lifecycle script (pre/post-install, prepare) of the project or any
///     transitive dependency executes — the install phase runs zero untrusted
///     code, so it may keep network access to fetch dependencies.</item>
///   <item><b>Build</b> (<c>vite build</c>) does execute site-supplied code
///     (vite.config), so it runs with <b>no network at all</b> (<c>--network none</c>)
///     and the same scrubbed env — any code that runs cannot reach secrets,
///     other tenants, or the internet, so it is harmless.</item>
/// </list>
///
/// When no sandbox-runner is configured the builder falls back to running the
/// package manager directly (still with a scrubbed env and <c>--ignore-scripts</c>)
/// for local development; production sets <c>DCMS_BUILD_REQUIRE_SANDBOX=true</c>
/// so a missing sandbox fails the build instead of running untrusted code
/// unsandboxed. Returns the built static artifacts under dist/.
/// </summary>
public sealed class ReactAppBuilder(ILogger<ReactAppBuilder> logger, IHttpClientFactory httpClients, NpmAdvisories advisories)
{
    // Install can be slow on a cold cache (fetching from the registry); the build
    // itself should be quick. Both are hard-capped so a hung step can't wedge the
    // builder (a stuck build is also reaped server-side).
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(80);

    // Production sets it: refuse to run a build unsandboxed rather than expose the host.
    private static readonly bool SandboxRequired = string.Equals(
        Environment.GetEnvironmentVariable("DCMS_BUILD_REQUIRE_SANDBOX"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>A sandbox-runner workspace this build runs in.</summary>
    private sealed record Sandbox(SandboxRunnerClient Runner, string Id);

    private static bool IsBinaryPath(string path) => SiteFileMap.IsBinaryPath(path);

    /// <summary>
    /// Package-manager configuration that can execute code or redirect the install, and must
    /// never be honoured from an untrusted site tree. (SEC-02)
    /// </summary>
    public static bool IsForbiddenToolchainFile(string relative)
    {
        // As it will be written: "./x" and "a//x" are "x" and "a/x".
        var normalized = Path.GetRelativePath("/", Path.GetFullPath("/" + relative.Replace('\\', '/')));
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        if (name is ".pnpmfile.cjs" or ".pnpmfile.js" or ".npmrc" or ".yarnrc" or ".yarnrc.yml")
        {
            return true;
        }
        // npm would install from it instead of the package-lock.json that was checked (ADR 0051).
        if (normalized == "npm-shrinkwrap.json")
        {
            return true;
        }
        // Anything under a `.yarn/` directory (yarn Berry plugins/releases run as yarn itself).
        return normalized == ".yarn" || normalized.StartsWith(".yarn/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Build the site. All step output (install + build) is appended to
    /// <paramref name="log"/> so the caller can persist it whether the build
    /// succeeds or fails — a failing build must be inspectable in the IDE.
    /// </summary>
    public async Task<IReadOnlyList<BuiltArtifact>> BuildAsync(
        string definitionSnapshotJson, string workDir, StringBuilder log, CancellationToken ct)
    {
        var files = ParseFileMap(definitionSnapshotJson);
        if (files.Count == 0)
        {
            throw new InvalidOperationException("This site has no files to build. Add its source in the editor, then publish.");
        }

        foreach (var (relative, content) in files)
        {
            if (!SiteFileMap.IsSafePath(relative))
            {
                throw new InvalidOperationException($"Illegal path in file map: {relative}");
            }

            // SEC-02: `--ignore-scripts` stops lifecycle scripts but NOT package-manager config
            // files that run code by design — pnpm's `.pnpmfile.cjs` hooks and yarn 1's
            // `.yarnrc` `yarn-path` (which re-execs an arbitrary file). Those, plus `.npmrc`
            // (registry/auth override), never come from the tenant's tree: drop them before the
            // network-enabled install runs.
            if (IsForbiddenToolchainFile(relative))
            {
                log.AppendLine($"› Ignoring package-manager config file from the site tree: {relative}");
                continue;
            }
            var target = Path.Combine(workDir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (IsBinaryPath(relative))
            {
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(content);
                }
                catch (FormatException)
                {
                    throw new InvalidOperationException(
                        $"Binary file '{relative}' is not valid base64. Re-upload it in the site editor.");
                }
                await File.WriteAllBytesAsync(target, bytes, ct);
            }
            else
            {
                await File.WriteAllTextAsync(target, content, ct);
            }
        }

        if (!File.Exists(Path.Combine(workDir, "package.json")))
        {
            // Legacy site with no package.json (older sites relied on a platform-provided
            // toolchain). Synthesize a sensible default so it still builds; the site can
            // add its own package.json in the editor to control its dependencies.
            log.AppendLine("› No package.json found — using a default React + Vite project.");
            await File.WriteAllTextAsync(Path.Combine(workDir, "package.json"), DefaultPackageJson, ct);
        }

        await KeepFontLinksAsync(workDir, log, ct);
        var pm = PackageManager.Detect(workDir);
        log.AppendLine($"› Detected {pm.Name} project.");

        // A build is untrusted code. Refuse to run it unsandboxed where the operator
        // has demanded a sandbox (production), rather than silently exposing the host.
        if (SandboxRunnerClient.BaseAddress is null)
        {
            if (SandboxRequired)
            {
                throw new InvalidOperationException(
                    "The build sandbox is not configured but DCMS_BUILD_REQUIRE_SANDBOX is set. " +
                    "Set DCMS_SANDBOX_RUNNER_URL so builds run isolated.");
            }
            log.AppendLine("› Building unsandboxed (development mode) — install scripts are still disabled.");
            await PrepareLockAsync(pm, workDir, log, ct);
            return await InstallAndBuildAsync(pm, workDir, null, log, ct);
        }

        await PrepareLockAsync(pm, workDir, log, ct);
        var runner = new SandboxRunnerClient(httpClients.CreateClient(SandboxRunnerClient.Name));
        var workspace = await runner.CreateAsync(ct);
        try
        {
            log.AppendLine($"› Building in an isolated sandbox ({workspace.Image}{(workspace.Runtime is { } rt ? $", runtime={rt}" : "")}).");
            await runner.PutTreeAsync(workspace.Id, workDir, ct);
            return await InstallAndBuildAsync(pm, workDir, new Sandbox(runner, workspace.Id), log, ct);
        }
        finally
        {
            try
            {
                await runner.DeleteAsync(workspace.Id);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                logger.LogWarning(e, "Could not remove sandbox workspace {Workspace}; the runner's sweep will.", workspace.Id);
            }
        }
    }

    /// <summary>
    /// Has <c>ng build</c> leave a page's Google Fonts links as they are. By default it copies what they
    /// lead to into the page, and fails here: a build has no network. Changes this build's copy only.
    /// </summary>
    public static async Task KeepFontLinksAsync(string workDir, StringBuilder log, CancellationToken ct)
    {
        var path = Path.Combine(workDir, "angular.json");
        if (!File.Exists(path)) return;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException)
        {
            return; // The Angular CLI says what is wrong with it.
        }

        var changed = false;
        foreach (var (_, project) in root?["projects"] as JsonObject ?? [])
        {
            if ((project?["architect"] ?? project?["targets"])?["build"] is not JsonObject build) continue;
            if (build["options"] is not JsonObject options) build["options"] = options = [];
            Keep(options, whenUnset: true);
            foreach (var (_, configuration) in build["configurations"] as JsonObject ?? [])
            {
                if (configuration is JsonObject named) Keep(named, whenUnset: false);
            }
        }
        if (!changed) return;
        await File.WriteAllTextAsync(path, root!.ToJsonString(), ct);
        log.AppendLine("› Web fonts stay links in the page: a build has no network to copy them in.");

        void Keep(JsonObject options, bool whenUnset)
        {
            var optimization = options["optimization"];
            if (optimization is JsonObject parts)
            {
                if (parts["fonts"] is null || parts["fonts"] is JsonValue fonts && fonts.TryGetValue(out bool on) && !on) return;
                parts["fonts"] = false;
            }
            else if (optimization is null ? whenUnset : optimization is JsonValue value && value.TryGetValue(out bool all) && all)
            {
                options["optimization"] = new JsonObject { ["scripts"] = true, ["styles"] = true, ["fonts"] = false };
            }
            else
            {
                return;
            }
            changed = true;
        }
    }

    private async Task<IReadOnlyList<BuiltArtifact>> InstallAndBuildAsync(
        PackageManager pm, string workDir, Sandbox? sandbox, StringBuilder log, CancellationToken ct)
    {
        try
        {
            await RunPhaseAsync(BuildPhase.Install, pm.Exe, pm.InstallArgs, workDir,
                "install dependencies", InstallTimeout, sandbox, log, ct);
        }
        catch (InvalidOperationException) when (pm.IsNpm)
        {
            // `npm ci` refuses a lockfile that package.json has moved on from. Bring it up to date
            // and check it again: nothing is installed that was not checked.
            log.AppendLine("› The strict install failed — updating package-lock.json from package.json and trying again.");
            await RelockAsync(workDir, log, ct);
            await CheckAdvisoriesAsync(workDir, log, ct);
            if (sandbox is not null)
            {
                await sandbox.Runner.PutTreeAsync(sandbox.Id, workDir, ct);
            }
            await RunPhaseAsync(BuildPhase.Install, pm.Exe, pm.InstallArgs, workDir,
                "install dependencies", InstallTimeout, sandbox, log, ct);
        }
        catch (InvalidOperationException) when (pm.InstallFallbackArgs is { } fallback)
        {
            // A frozen lockfile can be out of sync with package.json. Retry with a lenient
            // install that updates it.
            log.AppendLine("› Strict install failed — retrying with a lenient install.");
            await RunPhaseAsync(BuildPhase.Install, pm.Exe, fallback, workDir,
                "install dependencies", InstallTimeout, sandbox, log, ct);
        }
        await RunPhaseAsync(BuildPhase.Build, pm.Exe, pm.BuildArgs(workDir), workDir,
            "build", BuildTimeout, sandbox, log, ct);

        var dist = Path.Combine(workDir, "dist");
        if (sandbox is not null)
        {
            await sandbox.Runner.GetDistAsync(sandbox.Id, dist, ct);
        }
        if (!Directory.Exists(dist))
        {
            var produced = Directory.Exists(workDir)
                ? string.Join(", ", Directory.EnumerateDirectories(workDir).Select(Path.GetFileName).Where(n => n != "node_modules"))
                : "";
            throw new InvalidOperationException(
                $"The build did not produce a dist/ directory. DCMS publishes that folder — check the build script and where vite.config or angular.json writes. Top-level folders produced: {(produced.Length == 0 ? "(none)" : produced)}.");
        }

        dist = OutputFolder(dist);
        return Directory.EnumerateFiles(dist, "*", SearchOption.AllDirectories)
            .Where(p => !IsSymlink(p))
            .Select(p => new BuiltArtifact(
                Path.GetRelativePath(dist, p).Replace(Path.DirectorySeparatorChar, '/'),
                p,
                StaticSiteFiles.ContentTypeFor(p)))
            .ToList();
    }

    /// <summary>
    /// The folder of <paramref name="dist"/> that is the site. The Angular CLI's own default is
    /// <c>dist/&lt;project&gt;/browser</c>, beside what only a server would run.
    /// </summary>
    public static string OutputFolder(string dist)
    {
        if (File.Exists(Path.Combine(dist, "index.html"))) return dist;
        var browser = Directory.EnumerateDirectories(dist).Prepend(dist)
            .Select(d => Path.Combine(d, "browser"))
            .Where(d => File.Exists(Path.Combine(d, "index.html")))
            .Take(2).ToList();
        // More than one is a workspace of several applications: which is the site is not for DCMS to guess.
        return browser.Count == 1 ? browser[0] : dist;
    }

    /// <summary>A lock for every npm site, and what npm's advisories say about whichever lock there is (ADR 0051).</summary>
    private async Task PrepareLockAsync(PackageManager pm, string workDir, StringBuilder log, CancellationToken ct)
    {
        var lockPath = Path.Combine(workDir, NpmLock.Lockfile);
        if (pm.IsNpm && File.Exists(lockPath) && !SiteLock.IsCurrent(await File.ReadAllTextAsync(lockPath, ct)))
        {
            log.AppendLine("› package-lock.json is not one npm 7 or later wrote: writing it anew.");
            File.Delete(lockPath);
            await RelockAsync(workDir, log, ct);
        }
        else if (pm.IsNpm && !File.Exists(lockPath))
        {
            log.AppendLine("› No lockfile: choosing versions now. Commit a package-lock.json (change any package in the editor) to keep them the same between publishes.");
            await RelockAsync(workDir, log, ct);
        }
        await CheckAdvisoriesAsync(workDir, log, ct);
    }

    private async Task RelockAsync(string workDir, StringBuilder log, CancellationToken ct)
    {
        var lockPath = Path.Combine(workDir, NpmLock.Lockfile);
        try
        {
            var locked = await LockAsync(new PackageLockRequest(
                await File.ReadAllTextAsync(Path.Combine(workDir, NpmLock.Manifest), ct),
                File.Exists(lockPath) ? await File.ReadAllTextAsync(lockPath, ct) : null, []), log, ct);
            await File.WriteAllTextAsync(lockPath, locked.Lockfile, ct);
        }
        catch (PackageException e)
        {
            throw new InvalidOperationException($"Failed to choose package versions.\n{e.Message}", e);
        }
    }

    private async Task CheckAdvisoriesAsync(string workDir, StringBuilder log, CancellationToken ct)
    {
        var locked = LockedVersions.Read(name => Path.Combine(workDir, name) is var path && File.Exists(path) ? File.ReadAllText(path) : null);
        if (await advisories.CheckAsync(locked, ct) is not { } known)
        {
            log.AppendLine("› npm's security advisories could not be read; the packages were not checked.");
            return;
        }
        var shown = known.Where(a => a.Malware || !a.Dev).ToList();
        log.AppendLine($"› Checked {locked.Count} package(s) against npm's security advisories: {(shown.Count == 0 ? "none known" : $"{shown.Count} known")} in what visitors receive"
                       + (known.Count > shown.Count ? $", {known.Count - shown.Count} in build tools only." : "."));
        foreach (var a in shown.Take(50))
        {
            log.AppendLine($"  {(a.Malware ? "MALWARE" : a.Severity)}: {a.Name}@{a.Version} — {a.Title} ({a.Url})");
        }
        if (known.Any(a => a.Malware))
        {
            throw new InvalidOperationException(NpmAdvisories.Refusal(known.Where(a => a.Malware)));
        }
    }

    /// <summary>
    /// npm resolves the changes and writes the lockfile, in a sandbox workspace holding the two files
    /// and nothing else. They sit in <c>dist/</c>, the one folder a workspace hands back.
    /// </summary>
    public async Task<PackageLockResult> LockAsync(PackageLockRequest request, StringBuilder log, CancellationToken ct)
    {
        var prepared = SiteLock.Prepare(request);
        var root = Directory.CreateTempSubdirectory("dcms-lock-").FullName;
        var dist = Path.Combine(root, "dist");
        var manifestPath = Path.Combine(dist, NpmLock.Manifest);
        var lockPath = Path.Combine(dist, NpmLock.Lockfile);
        Sandbox? sandbox = null;
        var said = log.Length;
        try
        {
            Directory.CreateDirectory(dist);
            await File.WriteAllTextAsync(manifestPath, prepared.Manifest, ct);
            if (prepared.Lockfile.Length > 0) await File.WriteAllTextAsync(lockPath, prepared.Lockfile, ct);
            if (SandboxRunnerClient.BaseAddress is not null)
            {
                var runner = new SandboxRunnerClient(httpClients.CreateClient(SandboxRunnerClient.Name));
                sandbox = new Sandbox(runner, (await runner.CreateAsync(ct)).Id);
                await runner.PutTreeAsync(sandbox.Id, root, ct);
            }
            else if (SandboxRequired)
            {
                throw new InvalidOperationException("The build sandbox is not configured but DCMS_BUILD_REQUIRE_SANDBOX is set.");
            }

            const string Install = "install --prefix dist --package-lock-only --ignore-scripts --no-audit --no-fund";
            try
            {
                await RunPhaseAsync(BuildPhase.Install, "npm", Install, root, "choose package versions", LockTimeout, sandbox, log, ct);
            }
            catch (InvalidOperationException) when (log.ToString(said, log.Length - said).Contains("ERESOLVE", StringComparison.Ordinal))
            {
                // Two packages want different versions of a third (often a React older than the site's).
                // --force still installs peers, where --legacy-peer-deps would leave them all out.
                log.AppendLine("› Packages disagree about a shared dependency; accepting the closest fit.");
                await RunPhaseAsync(BuildPhase.Install, "npm", Install + " --force", root, "choose package versions", LockTimeout, sandbox, log, ct);
            }
            if (sandbox is not null) await sandbox.Runner.GetDistAsync(sandbox.Id, dist, ct);
            if (!File.Exists(lockPath)) throw new PackageException("npm wrote no lockfile.");
            return SiteLock.Pin(new PackageLockResult(prepared.Manifest, await File.ReadAllTextAsync(lockPath, ct)), request.Changes);
        }
        catch (InvalidOperationException e) when (e.Message.Contains("npm e", StringComparison.OrdinalIgnoreCase))
        {
            throw new PackageException(SiteLock.Problem(log.ToString(said, log.Length - said)));
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("Timed out", StringComparison.Ordinal))
        {
            throw new PackageException("npm took too long to choose versions. Try fewer packages at once.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { /* a temp folder */ }
            if (sandbox is not null)
            {
                try
                {
                    await sandbox.Runner.DeleteAsync(sandbox.Id);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException or OperationCanceledException)
                {
                    logger.LogWarning(e, "Could not remove sandbox workspace {Workspace}; the runner's sweep will.", sandbox.Id);
                }
            }
        }
    }

    // Fallback project for a legacy site that shipped no package.json. Such sites were
    // authored against the platform's fixed dependency palette (before builds became
    // bring-your-own-deps), so the synthesized default MUST provide that whole palette
    // — otherwise their vite.config/source imports (e.g. @tailwindcss/vite, react-router,
    // lucide-react) fail to resolve. Keep this in sync with
    // packages/site-builder-toolchain/package.json (the same palette the IDE surfaces).
    private const string DefaultPackageJson = """
        {
          "name": "site",
          "private": true,
          "type": "module",
          "scripts": { "build": "vite build" },
          "dependencies": {
            "@emotion/react": "11.14.0",
            "@emotion/styled": "11.14.1",
            "@mui/icons-material": "7.3.5",
            "@mui/material": "7.3.5",
            "@popperjs/core": "2.11.8",
            "@radix-ui/react-accordion": "1.2.3",
            "@radix-ui/react-alert-dialog": "1.1.6",
            "@radix-ui/react-aspect-ratio": "1.1.2",
            "@radix-ui/react-avatar": "1.1.3",
            "@radix-ui/react-checkbox": "1.1.4",
            "@radix-ui/react-collapsible": "1.1.3",
            "@radix-ui/react-context-menu": "2.2.6",
            "@radix-ui/react-dialog": "1.1.6",
            "@radix-ui/react-dropdown-menu": "2.1.6",
            "@radix-ui/react-hover-card": "1.1.6",
            "@radix-ui/react-label": "2.1.2",
            "@radix-ui/react-menubar": "1.1.6",
            "@radix-ui/react-navigation-menu": "1.2.5",
            "@radix-ui/react-popover": "1.1.6",
            "@radix-ui/react-progress": "1.1.2",
            "@radix-ui/react-radio-group": "1.2.3",
            "@radix-ui/react-scroll-area": "1.2.3",
            "@radix-ui/react-select": "2.1.6",
            "@radix-ui/react-separator": "1.1.2",
            "@radix-ui/react-slider": "1.2.3",
            "@radix-ui/react-slot": "1.1.2",
            "@radix-ui/react-switch": "1.1.3",
            "@radix-ui/react-tabs": "1.1.3",
            "@radix-ui/react-toggle": "1.1.2",
            "@radix-ui/react-toggle-group": "1.1.2",
            "@radix-ui/react-tooltip": "1.1.8",
            "class-variance-authority": "0.7.1",
            "clsx": "2.1.1",
            "cmdk": "1.1.1",
            "date-fns": "3.6.0",
            "embla-carousel-react": "8.6.0",
            "input-otp": "1.4.2",
            "lucide-react": "0.487.0",
            "motion": "12.23.24",
            "next-themes": "0.4.6",
            "react": "19.2.7",
            "react-day-picker": "8.10.1",
            "react-dnd": "16.0.1",
            "react-dnd-html5-backend": "16.0.1",
            "react-dom": "19.2.7",
            "react-hook-form": "7.55.0",
            "react-popper": "2.3.0",
            "react-resizable-panels": "2.1.7",
            "react-responsive-masonry": "2.7.1",
            "react-router": "7.18.5",
            "react-slick": "0.31.0",
            "recharts": "2.15.2",
            "slick-carousel": "1.8.1",
            "sonner": "2.0.3",
            "tailwind-merge": "3.2.0",
            "tw-animate-css": "1.3.8",
            "vaul": "1.1.2"
          },
          "devDependencies": {
            "@tailwindcss/vite": "4.1.12",
            "@types/react": "19.2.17",
            "@types/react-dom": "19.2.3",
            "@types/react-slick": "0.23.13",
            "@vitejs/plugin-react": "4.7.0",
            "tailwindcss": "4.1.12",
            "typescript": "5.9.2",
            "vite": "6.4.6"
          }
        }
        """;

    private static Dictionary<string, string> ParseFileMap(string snapshotJson) =>
        SiteFileMap.Parse(snapshotJson);

    // A build may emit symlinks into dist/ (e.g. pointing at /proc, secrets, or
    // sibling paths); never upload a symlink's target as an artifact.
    private static bool IsSymlink(string path)
    {
        try { return File.ResolveLinkTarget(path, returnFinalTarget: false) is not null; }
        catch { return false; }
    }

    private enum BuildPhase { Install, Build }

    /// <summary>
    /// Resolves which package manager to drive from the committed lockfile and
    /// whether the project defines its own build script. Install always runs with
    /// lifecycle scripts disabled so no package can execute code during install.
    /// </summary>
    private sealed record PackageManager(
        string Name, string Exe, string InstallArgs, string? InstallFallbackArgs, Func<string, string> BuildArgs)
    {
        public bool IsNpm => Exe == "npm";

        public static PackageManager Detect(string workDir)
        {
            bool Has(string f) => File.Exists(Path.Combine(workDir, f));
            var hasBuildScript = HasBuildScript(workDir);

            if (Has("pnpm-lock.yaml"))
            {
                // --ignore-pnpmfile: a leftover .pnpmfile.cjs is already stripped from the tree,
                // but the flag is defence in depth against one arriving another way. (SEC-02)
                return new PackageManager("pnpm", "pnpm",
                    "install --frozen-lockfile --ignore-scripts --ignore-pnpmfile",
                    "install --no-frozen-lockfile --ignore-scripts --ignore-pnpmfile",
                    _ => hasBuildScript ? "run build" : "exec vite build");
            }
            if (Has("yarn.lock"))
            {
                return new PackageManager("yarn", "yarn",
                    "install --frozen-lockfile --ignore-scripts", "install --ignore-scripts",
                    _ => hasBuildScript ? "run build" : "exec vite build");
            }
            // Default to npm, always from a lockfile: one is made when the site has none.
            // --legacy-peer-deps: npm's strict peer resolution rejects trees that pnpm
            // (which the palette was designed for) installs fine — e.g. react-day-picker
            // declaring react ^16/17/18 against the palette's react 19. Tolerate it so
            // legacy no-lockfile sites on the synthesized palette still build.
            return new PackageManager("npm", "npm",
                "ci --no-audit --no-fund --ignore-scripts --legacy-peer-deps",
                null,
                _ => hasBuildScript ? "run build" : "exec -- vite build");
        }

        private static bool HasBuildScript(string workDir)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(workDir, "package.json")));
                return doc.RootElement.TryGetProperty("scripts", out var scripts) &&
                       scripts.ValueKind == JsonValueKind.Object &&
                       scripts.TryGetProperty("build", out var b) &&
                       b.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(b.GetString());
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Runs one build phase in the sandbox-runner workspace (production) or, without one,
    /// directly with a scrubbed environment (dev).
    /// </summary>
    private async Task RunPhaseAsync(
        BuildPhase phase, string pmExe, string pmArgs, string workDir, string label,
        TimeSpan timeout, Sandbox? sandbox, StringBuilder log, CancellationToken ct)
    {
        var pmArgv = pmArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (sandbox is null)
        {
            // Dev direct path: the package manager runs here, so HOME is the (discarded)
            // work dir — package managers write cache/state under it.
            var env = SandboxEnv(includeRegistry: phase == BuildPhase.Install);
            env["HOME"] = workDir;
            await RunAsync(pmExe, pmArgv, workDir, label, timeout, log, env, ct);
            return;
        }

        log.AppendLine($"$ {pmExe} {string.Join(' ', pmArgv)}");
        // The runner enforces the timeout; this only stops waiting on a runner that went quiet.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout + TimeSpan.FromMinutes(2));
        var step = phase == BuildPhase.Install ? SandboxStep.Install : SandboxStep.Build;
        var result = await sandbox.Runner.RunAsync(sandbox.Id,
            new SandboxRunRequest(step, [pmExe, .. pmArgv], (int)timeout.TotalSeconds), wait.Token);
        if (result.Output.Length > 0)
        {
            log.AppendLine(result.Output);
        }
        if (result.TimedOut)
        {
            log.AppendLine($"✗ Timed out after {timeout.TotalMinutes:0} min during {label}.");
            throw new InvalidOperationException($"Timed out after {timeout.TotalMinutes:0} minutes while trying to {label}.");
        }
        if (result.ExitCode != 0)
        {
            logger.LogWarning("Build step `{File} {Args}` failed: {Output}", pmExe, string.Join(' ', pmArgv), Tail(result.Output, 4000));
            throw new InvalidOperationException($"Failed to {label}.\n{Tail(result.Output, 1500)}");
        }
    }

    /// <summary>
    /// The <b>only</b> environment variables an untrusted build is allowed to see.
    /// Everything else (Postgres/MinIO/Vault credentials inherited from the service
    /// process) is deliberately excluded. PATH is preserved so the package manager
    /// resolves; HOME is redirected into the (discarded) work dir.
    /// </summary>
    private static Dictionary<string, string> SandboxEnv(bool includeRegistry)
    {
        // HOME is set by the caller per execution path (/work in the sandbox, the
        // work dir for the dev direct path).
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin",
            ["CI"] = "1",
            ["npm_config_audit"] = "false",
            ["npm_config_fund"] = "false",
            ["npm_config_update_notifier"] = "false",
            ["ADBLOCK"] = "1",
            ["DISABLE_OPENCOLLECTIVE"] = "1",
        };
        if (includeRegistry && Environment.GetEnvironmentVariable("DCMS_BUILD_REGISTRY") is { Length: > 0 } registry)
        {
            env["npm_config_registry"] = registry;
        }
        return env;
    }

    /// <summary>
    /// Spawns a process with a <b>fully replaced</b> environment (never the parent's,
    /// so secrets can't leak in), passing arguments via <see cref="ProcessStartInfo.ArgumentList"/>
    /// (no shell, no interpolation), draining both pipes, and enforcing a hard timeout
    /// with a process-tree kill. The direct dev path only: sandboxed steps run in sandbox-runner.
    /// </summary>
    private async Task RunAsync(
        string fileName, IReadOnlyList<string> argv, string workDir, string label,
        TimeSpan timeout, StringBuilder log, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        log.AppendLine($"$ {fileName} {string.Join(' ', argv)}");
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workDir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in argv)
        {
            startInfo.ArgumentList.Add(a);
        }
        // ProcessStartInfo.Environment is pre-seeded with the parent process's full
        // environment. Clear it so an untrusted build inherits nothing — then add only the
        // allow-listed values.
        startInfo.Environment.Clear();
        foreach (var (k, v) in env)
        {
            startInfo.Environment[k] = v;
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        // Drain both pipes while the process runs — package managers report failures
        // on stdout, and letting either buffer fill would deadlock the build.
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            var partial = string.Join('\n', (await stderr).Trim(), (await stdout).Trim()).Trim();
            log.AppendLine(partial);
            log.AppendLine($"✗ Timed out after {timeout.TotalMinutes:0} min during {label}.");
            throw new InvalidOperationException($"Timed out after {timeout.TotalMinutes:0} minutes while trying to {label}.");
        }
        catch (OperationCanceledException)
        {
            // Host shutdown (ct cancelled): don't leave the package manager running.
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw;
        }

        var output = string.Join('\n', (await stdout).Trim(), (await stderr).Trim()).Trim();
        if (output.Length > 0) log.AppendLine(output);

        if (process.ExitCode != 0)
        {
            logger.LogWarning("Build step `{File} {Args}` failed: {Output}", fileName, string.Join(' ', argv), output);
            var tail = Tail(output, 1500);
            throw new InvalidOperationException($"Failed to {label}.\n{tail}");
        }
    }

    private static string Tail(string s, int max) =>
        s.Length <= max ? s : "…" + s[^max..];
}
