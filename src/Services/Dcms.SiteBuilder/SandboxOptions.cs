namespace Dcms.SiteBuilder;

/// <summary>
/// Configuration for the per-build sandbox, read once from the process environment.
/// A build is untrusted code, so install + build run in an ephemeral container the
/// builder launches over the Docker API (through a docker-socket-proxy that exposes
/// only container operations) rather than in the builder process itself.
///
/// Environment variables:
/// <list type="bullet">
///   <item><c>DCMS_BUILD_SANDBOX_IMAGE</c> — image that runs the build (node + pnpm/yarn).
///     When empty the sandbox is disabled (dev fallback).</item>
///   <item><c>DCMS_BUILD_REQUIRE_SANDBOX=true</c> — fail a build rather than run it
///     unsandboxed (set in production).</item>
///   <item><c>DCMS_BUILD_RUNTIME</c> — optional container runtime, e.g. <c>runsc</c> (gVisor).</item>
///   <item><c>DCMS_BUILD_NETWORK_INSTALL</c> — docker network for the install phase
///     (default: the daemon default bridge). Install runs <c>--ignore-scripts</c> so no
///     untrusted code executes even with network.</item>
///   <item><c>DCMS_BUILD_NETWORK_BUILD</c> — docker network for the build phase
///     (default <c>none</c>): the build executes site code, so it gets no network.</item>
///   <item><c>DCMS_BUILD_MEM</c> / <c>DCMS_BUILD_CPUS</c> / <c>DCMS_BUILD_PIDS</c> —
///     per-build limits (defaults 2g / 2 / 512).</item>
///   <item><c>DCMS_BUILD_REGISTRY</c> — optional npm registry URL for installs.</item>
/// </list>
/// Each build gets its own docker volume at /work, filled and emptied with <c>docker cp</c>
/// (<see cref="SandboxTar"/>): no host path is shared with the sandbox (SR2, #682).
/// </summary>
public sealed class SandboxOptions
{
    public string? Image { get; private init; }
    public bool Required { get; private init; }
    public string? Runtime { get; private init; }
    public string? DockerHost { get; private init; }
    public string? Registry { get; private init; }
    private string? InstallNetwork { get; init; }
    private string BuildNetwork { get; init; } = "none";
    private string Memory { get; init; } = "2g";
    private string Cpus { get; init; } = "2";
    private string Pids { get; init; } = "512";

    public bool Enabled => !string.IsNullOrWhiteSpace(Image);

    public static SandboxOptions FromEnvironment()
    {
        static string? Env(string k)
        {
            var v = Environment.GetEnvironmentVariable(k);
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }

        return new SandboxOptions
        {
            Image = Env("DCMS_BUILD_SANDBOX_IMAGE"),
            Required = string.Equals(Env("DCMS_BUILD_REQUIRE_SANDBOX"), "true", StringComparison.OrdinalIgnoreCase),
            Runtime = Env("DCMS_BUILD_RUNTIME"),
            DockerHost = Env("DOCKER_HOST"),
            Registry = Env("DCMS_BUILD_REGISTRY"),
            InstallNetwork = Env("DCMS_BUILD_NETWORK_INSTALL"),
            BuildNetwork = Env("DCMS_BUILD_NETWORK_BUILD") ?? "none",
            Memory = Env("DCMS_BUILD_MEM") ?? "2g",
            Cpus = Env("DCMS_BUILD_CPUS") ?? "2",
            Pids = Env("DCMS_BUILD_PIDS") ?? "512",
        };
    }

    /// <summary>
    /// Builds the <c>docker run …</c> argument vector that runs
    /// <paramref name="pmExe"/> <paramref name="pmArgv"/> inside a locked-down,
    /// ephemeral container with the build's volume at /work. The command runs under
    /// <c>timeout</c> inside the container, so it ends even if this service dies mid-build.
    /// </summary>
    /// <param name="install">
    /// True for the install phase (may use network to fetch dependencies; runs no
    /// untrusted code thanks to <c>--ignore-scripts</c>); false for the build phase
    /// (executes site code, so it gets no network).
    /// </param>
    public IReadOnlyList<string> BuildDockerArgv(
        bool install, string pmExe, IReadOnlyList<string> pmArgv,
        string workDir, IReadOnlyDictionary<string, string> containerEnv, TimeSpan timeout)
    {
        var network = install ? (InstallNetwork ?? "bridge") : BuildNetwork;

        var argv = new List<string>
        {
            "run", "--rm", "--init",
            // REL-01: name and label the container so a build that outlives its timeout (the
            // `docker` CLI is what the builder kills, not the container it attached to) can be
            // force-removed by name, and a startup sweep can find strays by label.
            "--name", ContainerName(workDir),
            "--label", "dcms.build=1",
            "--stop-timeout", "5",
            "--network", network,
            "--read-only",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=512m",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--memory", Memory,
            "--cpus", Cpus,
            "--pids-limit", Pids,
            "-v", $"{VolumeName(workDir)}:/work",
            "-w", "/work",
        };

        if (!string.IsNullOrWhiteSpace(Runtime))
        {
            argv.Add("--runtime");
            argv.Add(Runtime!);
        }

        // Only the allow-listed build env crosses into the container. PATH is the
        // image's own, so it is never overridden from the host.
        foreach (var (k, v) in containerEnv)
        {
            if (string.Equals(k, "PATH", StringComparison.Ordinal))
            {
                continue;
            }
            argv.Add("-e");
            argv.Add($"{k}={v}");
        }

        argv.Add(Image!);
        // A minute past the builder's own limit, which reports the timeout when it is alive.
        argv.AddRange(["timeout", "-s", "KILL", ((int)timeout.TotalSeconds + 60).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        argv.Add(pmExe);
        argv.AddRange(pmArgv);
        return argv;
    }

    /// <summary>Deterministic per-build container name, derived from the unique work-dir leaf, so
    /// a leaked container can be removed by name and swept by label. (REL-01)</summary>
    public static string ContainerName(string workDir) =>
        "dcms-build-" + Path.GetFileName(workDir.TrimEnd('/', '\\'));

    /// <summary>The build's /work volume. It is held by <see cref="HolderName"/>, a container that is
    /// created but never started, from which the tree is copied in and dist/ copied out; while it
    /// exists the label sweep cannot prune the volume from under the build.</summary>
    public static string VolumeName(string workDir) => ContainerName(workDir);

    public static string HolderName(string workDir) => ContainerName(workDir) + "-io";
}
