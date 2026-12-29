using System.Globalization;
using Dcms.Shared.Contracts.Sandbox;

namespace Dcms.SandboxRunner;

/// <summary>
/// The one sandbox profile, read once from the environment. Everything about the container is
/// decided here, never by the caller: the caller picks a step and a package-manager command.
///
/// Environment variables:
/// <list type="bullet">
///   <item><c>DCMS_BUILD_SANDBOX_IMAGE</c> — image that runs the build (node + pnpm/yarn). Required.</item>
///   <item><c>DCMS_BUILD_RUNTIME</c> — optional container runtime, e.g. <c>runsc</c> (gVisor);
///     scripts/deploy.sh sets it when the host has gVisor.</item>
///   <item><c>DCMS_BUILD_NETWORK_INSTALL</c> — docker network for the install step
///     (default: the daemon default bridge). Install runs <c>--ignore-scripts</c> so no
///     untrusted code executes even with network.</item>
///   <item><c>DCMS_BUILD_PROXY</c> — the npm-only proxy installs go out through (ADR 0051). Where it
///     is set the install network should be internal, so the proxy is the only way out. By address,
///     not name: gVisor cannot use docker's embedded DNS.</item>
///   <item><c>DCMS_BUILD_NETWORK_BUILD</c> — docker network for the build step
///     (default <c>none</c>): the build executes site code, so it gets no network.</item>
///   <item><c>DCMS_BUILD_MEM</c> / <c>DCMS_BUILD_CPUS</c> / <c>DCMS_BUILD_PIDS</c> —
///     per-step limits (defaults 2g / 2 / 512).</item>
///   <item><c>DCMS_BUILD_REGISTRY</c> — optional npm registry URL for installs.</item>
///   <item><c>DCMS_FN_SANDBOX_IMAGE</c> — the functions-sandbox image (ADR 0041); without it no
///     function sandbox starts.</item>
///   <item><c>DCMS_FN_RUNTIME</c> — the function sandboxes' runtime, <c>runsc-fn</c> (gVisor making
///     its agent's socket on the host); scripts/deploy.sh sets it when the host has it.</item>
///   <item><c>DCMS_FN_SOCKET_VOLUME</c> — the volume of the sandboxes' agent sockets, shared with
///     script-runner (default <c>dcms-fn-sockets</c>); a sandbox mounts only its own directory of it.</item>
///   <item><c>DCMS_FN_PIDS</c> — per-sandbox process limit (256); <c>DCMS_FN_IDLE_SECONDS</c> — how
///     long an unused sandbox lives (900). Memory and CPUs are the workspace's, asked for per sandbox
///     (<see cref="FunctionSize"/>).</item>
/// </list>
/// Each workspace is a docker volume at /work, filled and emptied with <c>docker cp</c>: no
/// host path is shared with the sandbox (SR2, #682).
/// </summary>
public sealed class SandboxOptions
{
    /// <summary>The package managers a step may run.</summary>
    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.Ordinal) { "npm", "pnpm", "yarn" };

    public static readonly TimeSpan MaxStepTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The free space a step must leave on the host's disk, which Postgres shares: at most 8 GB used by
    /// the step, and never the last 5 GB. Docker cannot cap a volume, and measuring the workspace could be
    /// dodged (a deleted file still held open takes space no listing shows), so the disk itself is watched.
    /// </summary>
    public static long DiskFloor(long freeAtStart) => Math.Max(5L << 30, freeAtStart - (8L << 30));

    public string Image { get; private init; } = "";
    public string? Runtime { get; private init; }
    private string? Registry { get; init; }
    private string? InstallNetwork { get; init; }
    private string? Proxy { get; init; }
    private string BuildNetwork { get; init; } = "none";
    private string Memory { get; init; } = "2g";
    private string Cpus { get; init; } = "2";
    private string Pids { get; init; } = "512";
    public string? FunctionImage { get; private init; }
    internal string? FunctionRuntime { get; init; }
    private string FunctionSocketVolume { get; init; } = "dcms-fn-sockets";
    private string FunctionPids { get; init; } = "256";
    private string FunctionIdleSeconds { get; init; } = "900";

    public static SandboxOptions FromEnvironment(Func<string, string?>? lookup = null)
    {
        lookup ??= Environment.GetEnvironmentVariable;
        string? Env(string k) => lookup(k) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;

        return new SandboxOptions
        {
            Image = Env("DCMS_BUILD_SANDBOX_IMAGE")
                ?? throw new InvalidOperationException("DCMS_BUILD_SANDBOX_IMAGE is not set: sandbox-runner has nothing to run builds in."),
            Runtime = Env("DCMS_BUILD_RUNTIME"),
            Registry = Env("DCMS_BUILD_REGISTRY"),
            InstallNetwork = Env("DCMS_BUILD_NETWORK_INSTALL"),
            Proxy = Env("DCMS_BUILD_PROXY"),
            BuildNetwork = Env("DCMS_BUILD_NETWORK_BUILD") ?? "none",
            Memory = Env("DCMS_BUILD_MEM") ?? "2g",
            Cpus = Env("DCMS_BUILD_CPUS") ?? "2",
            Pids = Env("DCMS_BUILD_PIDS") ?? "512",
            FunctionImage = Env("DCMS_FN_SANDBOX_IMAGE"),
            FunctionRuntime = Env("DCMS_FN_RUNTIME"),
            FunctionSocketVolume = Env("DCMS_FN_SOCKET_VOLUME") ?? "dcms-fn-sockets",
            FunctionPids = Env("DCMS_FN_PIDS") ?? "256",
            FunctionIdleSeconds = Env("DCMS_FN_IDLE_SECONDS") ?? "900",
        };
    }

    /// <summary>
    /// The <c>docker run …</c> argument vector for one step: a locked-down, ephemeral container
    /// with the workspace volume at /work. The command runs under <c>timeout</c> inside the
    /// container too, so it ends even if this service dies mid-step.
    /// </summary>
    public IReadOnlyList<string> RunArgv(SandboxStep step, string id, IReadOnlyList<string> command, TimeSpan timeout)
    {
        var install = step == SandboxStep.Install;
        var argv = new List<string>
        {
            "run", "--rm", "--init",
            // REL-01: named and labelled, so a step that outlives its timeout can be removed by
            // name and anything left behind is found by the workspace sweep.
            "--name", ContainerName(id),
            "--label", Label,
            "--stop-timeout", "5",
            "--network", install ? (InstallNetwork ?? "bridge") : BuildNetwork,
            "--read-only",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=512m",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--memory", Memory,
            "--cpus", Cpus,
            "--pids-limit", Pids,
            "-v", $"{VolumeName(id)}:/work",
            "-w", "/work",
        };
        if (Runtime is not null)
        {
            argv.AddRange(["--runtime", Runtime]);
        }
        // The only environment a build sees: no secret could be handed in even by mistake.
        // HOME is the (discarded) workspace, where package managers keep cache and state.
        foreach (var (k, v) in BuildEnv(install))
        {
            argv.AddRange(["-e", $"{k}={v}"]);
        }
        argv.Add(Image);
        // A minute past the runner's own limit, which reports the timeout when it is alive.
        argv.AddRange(["timeout", "-s", "KILL", ((int)timeout.TotalSeconds + 60).ToString(CultureInfo.InvariantCulture)]);
        argv.AddRange(command);
        return argv;
    }

    private IEnumerable<KeyValuePair<string, string>> BuildEnv(bool install)
    {
        yield return new("HOME", "/work");
        yield return new("CI", "1");
        yield return new("npm_config_audit", "false");
        yield return new("npm_config_fund", "false");
        yield return new("npm_config_update_notifier", "false");
        yield return new("ADBLOCK", "1");
        yield return new("DISABLE_OPENCOLLECTIVE", "1");
        // The registry is only consulted while installing; the build runs offline.
        if (!install)
        {
            yield break;
        }
        if (Registry is not null)
        {
            yield return new("npm_config_registry", Registry);
        }
        // Days a version must have been out before npm picks it: most hijacked releases are found and
        // pulled sooner. It decides what goes into a lock; one already locked installs as it is.
        yield return new("npm_config_min_release_age", "3");
        // The proxy refuses these anyway; npm says why.
        yield return new("npm_config_allow_git", "none");
        yield return new("npm_config_allow_remote", "none");
        if (Proxy is not null)
        {
            foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" })
            {
                yield return new(name, Proxy);
            }
            // corepack fetches a pinned pnpm or yarn with Node's own fetch.
            yield return new("NODE_USE_ENV_PROXY", "1");
        }
    }

    /// <summary>Why a step request is refused, or null. The command is the only free input: it runs
    /// inside the sandbox, after the image name, so it can name no docker option.</summary>
    public static string? Invalid(SandboxRunRequest run)
    {
        if (!Enum.IsDefined(run.Step))
        {
            return "Unknown step.";
        }
        if (run.Command is not { Count: > 0 and <= 32 } || !Commands.Contains(run.Command[0]))
        {
            return $"A step runs one of: {string.Join(", ", Commands)}.";
        }
        if (run.Command.Any(a => a is null || a.Length > 512 || a.Contains('\0')))
        {
            return "A command argument is missing, too long or holds a NUL.";
        }
        if (run.TimeoutSeconds < 1 || run.TimeoutSeconds > MaxStepTimeout.TotalSeconds)
        {
            return $"timeoutSeconds must be 1 to {MaxStepTimeout.TotalSeconds}.";
        }
        return null;
    }

    /// <summary>
    /// The <c>docker run …</c> argument vector of a tenant environment's function sandbox (ADR 0041):
    /// long-lived, detached, no network at all, its agent's socket the one way in. The key is checked
    /// by the caller (<see cref="IsFunctionKey"/>).
    /// </summary>
    public IReadOnlyList<string> FunctionArgv(string key, FunctionSize size)
    {
        var argv = new List<string>
        {
            "run", "-d", "--rm", "--init",
            "--name", FunctionContainerName(key),
            "--label", FunctionLabel,
            "--network", "none",
            "--read-only",
            "--tmpfs", "/tmp:rw,noexec,nosuid,nodev,size=256m",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--memory", $"{size.MemoryMb}m",
            "--cpus", size.Cpus.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--pids-limit", FunctionPids,
            // Its own directory of the socket volume, and nothing else of the host's or other tenants'.
            "--mount", $"type=volume,src={FunctionSocketVolume},dst=/run/dcms,volume-subpath={key}",
            "-e", $"DCMS_IDLE_SECONDS={FunctionIdleSeconds}",
            // What its agent names itself as: script-runner refuses any other answer on this socket.
            "-e", $"DCMS_SANDBOX_KEY={key}",
        };
        if (FunctionRuntime is not null)
        {
            argv.AddRange(["--runtime", FunctionRuntime]);
        }
        argv.Add(FunctionImage ?? throw new InvalidOperationException("DCMS_FN_SANDBOX_IMAGE is not set: there is no function sandbox to start."));
        return argv;
    }

    /// <summary>
    /// A sandbox's memory and CPUs: the workspace's limits (ADR 0042) as script-runner passes them,
    /// held to what this host gives any one sandbox. Absent, the platform defaults.
    /// </summary>
    public readonly record struct FunctionSize(int MemoryMb, int Cpus)
    {
        public const int MaxMemoryMb = 4096;
        public const int MaxCpus = 4;

        public static FunctionSize Of(int? memoryMb, int? cpus) => new(
            Math.Clamp(memoryMb ?? 768, 256, MaxMemoryMb),
            // Docker refuses more CPUs than the host has.
            Math.Clamp(cpus ?? 2, 1, Math.Min(MaxCpus, Environment.ProcessorCount)));

        /// <summary>As <c>docker inspect</c> shows it: <c>{{.HostConfig.Memory}} {{.HostConfig.NanoCpus}}</c>.</summary>
        public string Inspected => $"{MemoryMb * 1024L * 1024} {Cpus * 1_000_000_000L}";
    }

    /// <summary>A tenant environment, as script-runner names it: <c>{tenant:N}-{environment:N}</c>.</summary>
    public static bool IsFunctionKey(string key) =>
        key.Length == 65 && key[32] == '-' && Workspaces.IsId(key[..32]) && Workspaces.IsId(key[33..]);

    public const string FunctionLabel = "dcms.functions=1";

    public static string FunctionContainerName(string key) => "dcms-fn-" + key;

    public const string Label = "dcms.build=1";

    /// <summary>A step's container. One step runs at a time per workspace.</summary>
    public static string ContainerName(string id) => "dcms-build-" + id;

    public static string VolumeName(string id) => ContainerName(id);

    /// <summary>Created, never started: it holds the volume (so the sweep cannot prune it while the
    /// workspace lives) and is what the tree is copied into and dist/ out of.</summary>
    public static string HolderName(string id) => ContainerName(id) + "-io";
}
