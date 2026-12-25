using System.Diagnostics;
using System.Text;
using Dcms.Shared.Contracts.Sandbox;

namespace Dcms.SandboxRunner;


/// <summary>
/// Workspaces on the local docker daemon, through the `docker` CLI. A workspace is a labelled
/// volume plus a holder container that is created and never started (SandboxOptions.HolderName).
/// </summary>
public sealed class DockerBackend(SandboxOptions options, ILogger<DockerBackend> logger) : IWorkspaceBackend
{



    /// <summary>
    /// Creates a workspace. Sweeps first: what a caller or a dead runner left behind (holders
    /// over an hour old, then every labelled volume no container holds any more).
    /// </summary>
    public async Task<SandboxWorkspace> CreateAsync(CancellationToken ct)
    {
        foreach (var sweep in new[]
        {
            new[] { "container", "prune", "-f", "--filter", "label=" + SandboxOptions.Label, "--filter", "until=1h" },
            ["volume", "prune", "-af", "--filter", "label=" + SandboxOptions.Label],
        })
        {
            var (exit, _, error) = await DockerAsync(sweep, ct);
            if (exit != 0)
            {
                logger.LogWarning("Sandbox sweep `docker {Args}` failed: {Error}", string.Join(' ', sweep), error);
            }
        }

        var id = Guid.NewGuid().ToString("N");
        await DockerOrThrowAsync(["volume", "create", "--label", SandboxOptions.Label, SandboxOptions.VolumeName(id)], ct);
        await DockerOrThrowAsync(["create", "--name", SandboxOptions.HolderName(id), "--label", SandboxOptions.Label,
            "--network", "none", "-v", $"{SandboxOptions.VolumeName(id)}:/work", options.Image, "true"], ct);
        return new SandboxWorkspace(id, options.Image, options.Runtime);
    }

    /// <summary>Copies a tree into /work. The tar is re-written on the way, not passed through:
    /// only directories and regular files, relative paths, owned by the sandbox user, plain modes.</summary>
    public async Task PutTreeAsync(string id, Stream tar, CancellationToken ct)
    {
        var (exit, _, error) = await DockerAsync(["cp", "-a", "-", $"{SandboxOptions.HolderName(id)}:/work"], ct,
            stdin: (s, token) => Workspaces.NormalizeTreeAsync(tar, s, token));
        ThrowOnFailure(id, "cp", exit, error);
    }

    /// <summary>Runs one step to completion, its timeout enforced here and inside the container.</summary>
    public async Task<SandboxRunResult> RunAsync(string id, SandboxRunRequest request, CancellationToken ct)
    {
        var (holder, _, holderError) = await DockerAsync(["container", "inspect", "--format", "{{.Id}}", SandboxOptions.HolderName(id)], ct);
        // Checked first: `docker run -v` would otherwise create a fresh, unlabelled volume.
        ThrowOnFailure(id, "inspect", holder, holderError);

        var timeout = TimeSpan.FromSeconds(request.TimeoutSeconds);
        var argv = options.RunArgv(request.Step, id, request.Command, timeout);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        // This container's own root is on the same disk as docker's volumes.
        var disk = new DriveInfo("/");
        var floor = SandboxOptions.DiskFloor(disk.AvailableFreeSpace);
        var outOfDisk = false;
        await using var watch = new Timer(_ =>
        {
            if (disk.AvailableFreeSpace >= floor) return;
            outOfDisk = true;
            try { limit.Cancel(); } catch (ObjectDisposedException) { /* the step just ended */ }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        var output = new StringBuilder();
        try
        {
            var (exit, stdout, stderr) = await DockerAsync([.. argv], limit.Token, captureOutput: true);
            output.Append(stdout.Trim()).Append('\n').Append(stderr.Trim());
            return new SandboxRunResult(exit, Workspaces.Tail(output.ToString().Trim()), TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            // REL-01: killing the `docker` CLI does not stop the container it attached to.
            await DockerAsync(["rm", "-f", SandboxOptions.ContainerName(id)], CancellationToken.None);
            if (ct.IsCancellationRequested)
            {
                throw;
            }
            if (outOfDisk)
            {
                logger.LogWarning("Workspace {Workspace}: {Step} stopped, it left under {Floor} bytes of disk free.", id, request.Step, floor);
                return new SandboxRunResult(-1, "Stopped: this step used too much disk space.", TimedOut: false);
            }
            return new SandboxRunResult(-1, "", TimedOut: true);
        }
    }

    /// <summary>Streams /work/dist out as a tar, as `docker cp` makes it. False when there is none.</summary>
    public async Task<bool> GetDistAsync(string id, Stream destination, CancellationToken ct)
    {
        var (exit, _, error) = await DockerAsync(["cp", $"{SandboxOptions.HolderName(id)}:/work/dist", "-"], ct,
            stdout: (s, token) => s.CopyToAsync(destination, token));
        if (exit != 0 && error.Contains("Could not find the file", StringComparison.Ordinal))
        {
            return false;
        }
        ThrowOnFailure(id, "cp", exit, error);
        return true;
    }

    public async Task DeleteAsync(string id)
    {
        // Not the request's token: a caller that went away still gets its workspace removed.
        foreach (var argv in new[]
        {
            new[] { "rm", "-f", SandboxOptions.ContainerName(id), SandboxOptions.HolderName(id) },
            ["volume", "rm", "-f", SandboxOptions.VolumeName(id)],
        })
        {
            var (exit, _, error) = await DockerAsync(argv, CancellationToken.None);
            if (exit != 0)
            {
                logger.LogWarning("Sandbox cleanup `docker {Args}` failed (the next sweep retries): {Error}",
                    string.Join(' ', argv), error);
            }
        }
    }


    private static async Task DockerOrThrowAsync(string[] argv, CancellationToken ct)
    {
        var (exit, _, error) = await DockerAsync(argv, ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"docker {argv[0]} failed: {error}");
        }
    }

    private static void ThrowOnFailure(string id, string verb, int exit, string error)
    {
        if (exit == 0)
        {
            return;
        }
        if (error.Contains("No such container", StringComparison.Ordinal) || error.Contains("no such container", StringComparison.Ordinal))
        {
            throw new WorkspaceNotFoundException(id);
        }
        throw new InvalidOperationException($"docker {verb} failed: {error}");
    }



    // The image installs the CLI in /usr/local/bin; a dev box usually has it in /usr/bin.
    private static readonly string DockerPath = File.Exists("/usr/local/bin/docker") ? "/usr/local/bin/docker" : "/usr/bin/docker";

    // The CLI keeps its config under HOME: a directory only this process can write, not /tmp itself.
    private static readonly string DockerHome = Directory.CreateTempSubdirectory("dcms-docker-").FullName;

    /// <summary>One `docker` CLI call with a bare environment, stdin/stdout optionally streamed.
    /// Returns the exit code, stdout when captured, and stderr.</summary>
    internal static async Task<(int Exit, string Output, string Error)> DockerAsync(string[] argv, CancellationToken ct,
        Func<Stream, CancellationToken, Task>? stdin = null, Func<Stream, CancellationToken, Task>? stdout = null,
        bool captureOutput = false)
    {
        var startInfo = new ProcessStartInfo(DockerPath)
        {
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in argv)
        {
            startInfo.ArgumentList.Add(a);
        }
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        startInfo.Environment["HOME"] = DockerHome;

        using var process = Process.Start(startInfo)!;
        try
        {
            // Bounded while reading: a build can print without end, and this process has 256 MB.
            var error = Workspaces.ReadTailAsync(process.StandardError, ct);
            var output = captureOutput ? Workspaces.ReadTailAsync(process.StandardOutput, ct) : DrainAsync();
            IOException? fed = null;
            if (stdin is not null)
            {
                try
                {
                    await stdin(process.StandardInput.BaseStream, ct);
                }
                catch (IOException e)
                {
                    // docker stopped reading: it failed, and stderr says why. Unless it did not.
                    fed = e;
                }
                finally
                {
                    try { process.StandardInput.Close(); } catch (IOException) { /* already gone */ }
                }
            }
            var text = await output;
            await process.WaitForExitAsync(ct);
            // docker took a cut-off stream as a whole one: what it was given is not what was sent.
            if (fed is not null && process.ExitCode == 0)
            {
                throw new IOException($"`docker {argv[0]}` was not given all of its input: {fed.Message}", fed);
            }
            return (process.ExitCode, text, (await error).Trim());
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw;
        }

        async Task<string> DrainAsync()
        {
            var stream = process.StandardOutput.BaseStream;
            if (stdout is not null)
            {
                await stdout(stream, ct);
            }
            await stream.CopyToAsync(Stream.Null, ct);
            return "";
        }
    }
}
