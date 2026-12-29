extern alias SandboxRunnerApp;
using System.Formats.Tar;
using Dcms.Shared.Contracts.Sandbox;
using SandboxRunnerApp::Dcms.SandboxRunner;

namespace Dcms.IntegrationTests.Sites;

/// <summary>
/// sandbox-runner (SR3, #683) holds the container runtime so that site-builder does not. What it
/// lets a caller decide is the whole of its attack surface: a step and a package-manager command.
/// </summary>
public sealed class SandboxRunnerTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    private static SandboxOptions Options(string? runtime = "runsc") => SandboxOptions.FromEnvironment(name => name switch
    {
        "DCMS_BUILD_SANDBOX_IMAGE" => "dcms/site-build-sandbox:latest",
        "DCMS_BUILD_RUNTIME" => runtime,
        "DCMS_BUILD_REGISTRY" => "https://registry.example/",
        "DCMS_BUILD_NETWORK_INSTALL" => "dcms-npm-install",
        "DCMS_BUILD_PROXY" => "http://10.202.0.10:8888",
        "DCMS_FN_SANDBOX_IMAGE" => "registry.example/functions-sandbox@sha256:abc",
        "DCMS_FN_RUNTIME" => runtime is null ? null : "runsc-fn",
        _ => null,
    });

    private const string Key = "0123456789abcdef0123456789abcdef-fedcba9876543210fedcba9876543210";

    /// <summary>
    /// A tenant environment's function sandbox (ADR 0041) runs that tenant's code for as long as it
    /// lives: no network at all, nothing writable but its tmpfs, and of the host only its own
    /// socket directory. Escaping the worker inside it reaches nothing (the live probes are in ADR 0041).
    /// </summary>
    [Fact]
    public void A_function_sandbox_has_no_network_and_only_its_own_socket_directory()
    {
        var argv = Options().FunctionArgv(Key, SandboxOptions.FunctionSize.Of(null, null));

        argv.Should().ContainInConsecutiveOrder("--network", "none");
        argv.Should().ContainInConsecutiveOrder("--runtime", "runsc-fn");
        argv.Should().Contain(["--read-only", "--init", "--rm", "-d"]);
        argv.Should().ContainInConsecutiveOrder("--cap-drop", "ALL");
        argv.Should().ContainInConsecutiveOrder("--security-opt", "no-new-privileges");
        argv.Should().ContainInConsecutiveOrder("--name", $"dcms-fn-{Key}");
        argv.Where((_, i) => i > 0 && argv[i - 1] is "-v" or "--volume" or "--mount")
            .Should().Equal($"type=volume,src=dcms-fn-sockets,dst=/run/dcms,volume-subpath={Key}");
        argv.Should().NotContain(a => a.StartsWith("--privileged", StringComparison.Ordinal)
            || a.StartsWith("--cap-add", StringComparison.Ordinal) || a.Contains("docker.sock", StringComparison.Ordinal));
        argv.Should().ContainInConsecutiveOrder("-e", $"DCMS_SANDBOX_KEY={Key}");
        argv[^1].Should().Be("registry.example/functions-sandbox@sha256:abc");
    }

    /// <summary>The workspace's size (ADR 0042), held to what this host gives one sandbox.</summary>
    [Fact]
    public void A_function_sandbox_is_sized_by_its_workspace_within_the_host()
    {
        var argv = Options().FunctionArgv(Key, SandboxOptions.FunctionSize.Of(1024, 1));
        argv.Should().ContainInConsecutiveOrder("--memory", "1024m");
        argv.Should().ContainInConsecutiveOrder("--cpus", "1");

        SandboxOptions.FunctionSize.Of(null, null).Should().Be(new SandboxOptions.FunctionSize(768, Math.Min(2, Environment.ProcessorCount)));
        SandboxOptions.FunctionSize.Of(1_000_000, 64).MemoryMb.Should().Be(SandboxOptions.FunctionSize.MaxMemoryMb);
        SandboxOptions.FunctionSize.Of(1_000_000, 64).Cpus.Should().BeLessThanOrEqualTo(Environment.ProcessorCount);
        SandboxOptions.FunctionSize.Of(1, 0).Should().Be(new SandboxOptions.FunctionSize(256, 1));
        SandboxOptions.FunctionSize.Of(1024, 1).Inspected.Should().Be("1073741824 1000000000");
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef-fedcba9876543210fedcba9876543210", true)]
    [InlineData("0123456789abcdef0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcdef-../../../../etc/x0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcdef-fedcba9876543210fedcba987654321,", false)]
    public void Only_a_tenant_environment_names_a_function_sandbox(string key, bool valid) =>
        SandboxOptions.IsFunctionKey(key).Should().Be(valid);

    [Fact]
    public void A_step_runs_in_the_fixed_profile_with_only_its_workspace_mounted()
    {
        var install = Options().RunArgv(SandboxStep.Install, Id, ["pnpm", "install", "--ignore-scripts"], TimeSpan.FromMinutes(10));
        var build = Options().RunArgv(SandboxStep.Build, Id, ["pnpm", "run", "build"], TimeSpan.FromMinutes(8));

        foreach (var argv in new[] { install, build })
        {
            argv.Should().ContainInConsecutiveOrder("--runtime", "runsc");
            argv.Should().Contain(["--read-only", "--init", "--rm"]);
            argv.Should().ContainInConsecutiveOrder("--cap-drop", "ALL");
            argv.Should().ContainInConsecutiveOrder("--security-opt", "no-new-privileges");
            // The one mount: the workspace's own volume, never a host path.
            argv.Where((_, i) => i > 0 && argv[i - 1] is "-v" or "--volume" or "--mount")
                .Should().Equal($"dcms-build-{Id}:/work");
            argv.Should().NotContain(a => a.StartsWith("--privileged", StringComparison.Ordinal)
                || a.StartsWith("--cap-add", StringComparison.Ordinal) || a == "--user");
        }
        install.Should().ContainInConsecutiveOrder("--network", "dcms-npm-install");
        build.Should().ContainInConsecutiveOrder("--network", "none");
        install.Should().Contain("npm_config_registry=https://registry.example/");
        build.Should().NotContain(a => a.StartsWith("npm_config_registry", StringComparison.Ordinal));
        // The install goes out through the npm-only proxy, and picks no version younger than 3 days (ADR 0051).
        string[] installOnly = ["HTTPS_PROXY=http://10.202.0.10:8888", "npm_config_min_release_age=3", "npm_config_allow_remote=none"];
        install.Should().Contain(installOnly);
        build.Should().NotContain(installOnly);
        // The command comes after the image, under a time limit the container keeps by itself.
        install.SkipWhile(a => a != "dcms/site-build-sandbox:latest").Should()
            .Equal("dcms/site-build-sandbox:latest", "timeout", "-s", "KILL", "660", "pnpm", "install", "--ignore-scripts");
    }

    [Fact]
    public void Without_gVisor_on_the_host_the_step_uses_the_default_runtime()
    {
        Options(runtime: null).RunArgv(SandboxStep.Build, Id, ["npm", "run", "build"], TimeSpan.FromMinutes(1))
            .Should().NotContain("--runtime");
    }

    [Theory]
    [InlineData("sh", "-c", "id")]
    [InlineData("--privileged", "pnpm", "install")]
    [InlineData("node", "build.js", "")]
    public void A_step_runs_a_package_manager_and_nothing_else(string exe, string a1, string a2)
    {
        SandboxOptions.Invalid(new SandboxRunRequest(SandboxStep.Build, [exe, a1, a2], 60)).Should().NotBeNull();
    }

    [Fact]
    public void A_step_cannot_ask_for_more_time_than_the_ceiling()
    {
        SandboxOptions.Invalid(new SandboxRunRequest(SandboxStep.Install, ["yarn", "install"], 60)).Should().BeNull();
        SandboxOptions.Invalid(new SandboxRunRequest(SandboxStep.Install, ["yarn", "install"], 3600)).Should().NotBeNull();
        SandboxOptions.Invalid(new SandboxRunRequest(SandboxStep.Install, [], 60)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(29, 21)]
    [InlineData(12, 5)]
    [InlineData(3, 5)]
    public void A_step_may_use_8_GB_and_never_the_last_5(long freeGb, long floorGb) =>
        SandboxOptions.DiskFloor(freeGb << 30).Should().Be(floorGb << 30);

    [Fact]
    public async Task The_tree_is_rewritten_to_plain_files_owned_by_the_sandbox_user()
    {
        using var input = Tar(
            new PaxTarEntry(TarEntryType.Directory, "./") { Uid = 0, Mode = (UnixFileMode)0b111_111_111 },
            new PaxTarEntry(TarEntryType.RegularFile, "src/app.ts")
            {
                Uid = 0,
                Mode = UnixFileMode.SetUser | (UnixFileMode)0b111_111_111,
                DataStream = new MemoryStream("app"u8.ToArray()),
            },
            new PaxTarEntry(TarEntryType.SymbolicLink, "secrets") { LinkName = "/var/run/docker.sock" },
            new PaxTarEntry(TarEntryType.CharacterDevice, "kmsg") { DeviceMajor = 1, DeviceMinor = 11 });
        using var output = new MemoryStream();

        await Workspaces.NormalizeTreeAsync(input, output, TestContext.Current.CancellationToken);

        output.Position = 0;
        using var reader = new TarReader(output);
        var entries = new List<TarEntry>();
        while (await reader.GetNextEntryAsync(copyData: true, TestContext.Current.CancellationToken) is { } entry)
        {
            entries.Add(entry);
        }
        entries.Select(e => e.Name).Should().Equal("./", "src/app.ts");
        entries.Should().OnlyContain(e => e.Uid == Workspaces.SandboxUid && e.Gid == Workspaces.SandboxUid);
        entries[1].Mode.Should().Be((UnixFileMode)0b110_100_100);
        new StreamReader(entries[1].DataStream!).ReadToEnd().Should().Be("app");
    }

    [Fact]
    public async Task The_tree_streams_from_a_request_body_into_a_pipe_with_every_file()
    {
        // As the runner sees it: the request body and docker cp's stdin, neither seekable.
        using var tar = Tar(
            new PaxTarEntry(TarEntryType.Directory, "./"),
            new PaxTarEntry(TarEntryType.Directory, "src/"),
            new PaxTarEntry(TarEntryType.RegularFile, "src/app.ts") { DataStream = new MemoryStream("app"u8.ToArray()) },
            new PaxTarEntry(TarEntryType.RegularFile, "package.json") { DataStream = new MemoryStream("{}"u8.ToArray()) },
            new PaxTarEntry(TarEntryType.RegularFile, "public/big.txt") { DataStream = new MemoryStream(Big) });
        using var written = new MemoryStream();

        await Workspaces.NormalizeTreeAsync(new OneWay(tar), new OneWay(written), TestContext.Current.CancellationToken);

        written.Position = 0;
        using var reader = new TarReader(written);
        var files = new Dictionary<string, string>();
        while (await reader.GetNextEntryAsync(copyData: true, TestContext.Current.CancellationToken) is { } entry)
        {
            if (entry.DataStream is { } data) files[entry.Name] = new StreamReader(data).ReadToEnd();
        }
        files.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["src/app.ts"] = "app", ["package.json"] = "{}", ["public/big.txt"] = System.Text.Encoding.ASCII.GetString(Big),
        });
    }

    /// <summary>Many reads' worth, streamed through rather than held.</summary>
    private static readonly byte[] Big = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 300_000).Select(i => (char)('a' + i % 26) + "bcdefghij")));

    /// <summary>A stream that only goes forward, as a request body or a pipe does.</summary>
    private sealed class OneWay(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/cron.d/job")]
    [InlineData("src/../../outside.txt")]
    public async Task A_tree_reaching_outside_work_is_refused(string name)
    {
        using var input = Tar(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream([1]) });

        var copy = () => Workspaces.NormalizeTreeAsync(input, Stream.Null, TestContext.Current.CancellationToken);

        await copy.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("../../etc", false)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", false)]
    [InlineData("abc --privileged", false)]
    public void Only_a_runner_made_id_names_a_workspace(string id, bool valid) =>
        Workspaces.IsId(id).Should().Be(valid);

    [Fact]
    public async Task A_step_that_prints_without_end_keeps_only_the_tail()
    {
        // 5 million characters, the last of them a marker: far past the 1 MB the runner keeps.
        var flood = new string('x', 5_000_000) + "END";

        var kept = await Workspaces.ReadTailAsync(new StringReader(flood), TestContext.Current.CancellationToken);

        kept.Length.Should().BeLessThanOrEqualTo(1_000_001);
        kept.Should().StartWith("…").And.EndWith("END");
    }

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }
        stream.Position = 0;
        return stream;
    }
}
