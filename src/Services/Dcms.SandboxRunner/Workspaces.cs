using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.RegularExpressions;
using Dcms.Shared.Contracts.Sandbox;

namespace Dcms.SandboxRunner;

/// <summary>Thrown for a workspace that does not exist (any more): the API answers 404.</summary>
public sealed class WorkspaceNotFoundException(string id) : Exception($"No sandbox workspace {id}.");

/// <summary>
/// Workspaces over the local docker daemon, through the `docker` CLI. A workspace is a labelled
/// volume plus a holder container that is created and never started (SandboxOptions.HolderName).
/// </summary>
public sealed partial class Workspaces(SandboxOptions options, ILogger<Workspaces> logger)
{
    /// <summary>The sandbox image's `node` user. It owns every file it is given, so the build can
    /// rewrite any of them (yarn 1 rewrites an out-of-date yarn.lock in place).</summary>
    public const int SandboxUid = 1000;

    private const int MaxOutputChars = 1_000_000;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    public static bool IsId(string id) => IdPattern().IsMatch(id);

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
            stdin: (s, token) => NormalizeTreeAsync(tar, s, token));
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
        var output = new StringBuilder();
        try
        {
            var (exit, stdout, stderr) = await DockerAsync([.. argv], limit.Token, captureOutput: true);
            output.Append(stdout.Trim()).Append('\n').Append(stderr.Trim());
            return new SandboxRunResult(exit, Tail(output.ToString().Trim()), TimedOut: false);
        }
        catch (OperationCanceledException)
        {
            // REL-01: killing the `docker` CLI does not stop the container it attached to.
            await DockerAsync(["rm", "-f", SandboxOptions.ContainerName(id)], CancellationToken.None);
            if (ct.IsCancellationRequested)
            {
                throw;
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

    public static async Task NormalizeTreeAsync(Stream input, Stream output, CancellationToken ct)
    {
        await using var reader = new TarReader(input, leaveOpen: true);
        await using var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var isDir = entry.EntryType == TarEntryType.Directory;
            if (!isDir && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }
            var name = entry.Name;
            var segments = name.TrimEnd('/').Split('/');
            if (name.StartsWith('/') || name.Contains('\\') || name.Contains('\0')
                || segments.Any(s => s == ".." || (s.Length == 0 && name != "./")))
            {
                throw new InvalidDataException($"The tree holds a path outside /work: {name}");
            }
            var copy = new PaxTarEntry(isDir ? TarEntryType.Directory : TarEntryType.RegularFile, name)
            {
                Uid = SandboxUid,
                Gid = SandboxUid,
                Mode = isDir ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100,
            };
            if (!isDir)
            {
                copy.DataStream = entry.DataStream;
            }
            await writer.WriteEntryAsync(copy, ct);
        }
    }

    private async Task DockerOrThrowAsync(string[] argv, CancellationToken ct)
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

    private static string Tail(string s) => s.Length <= MaxOutputChars ? s : "…" + s[^MaxOutputChars..];

    /// <summary>Reads a stream to its end, keeping only the last <see cref="MaxOutputChars"/>.</summary>
    public static async Task<string> ReadTailAsync(TextReader reader, CancellationToken ct)
    {
        var tail = new StringBuilder();
        var buffer = new char[16 * 1024];
        var dropped = false;
        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > 2 * MaxOutputChars)
            {
                tail.Remove(0, tail.Length - MaxOutputChars);
                dropped = true;
            }
        }
        var text = Tail(tail.ToString());
        return dropped && !text.StartsWith('…') ? "…" + text : text;
    }

    /// <summary>One `docker` CLI call with a bare environment, stdin/stdout optionally streamed.
    /// Returns the exit code, stdout when captured, and stderr.</summary>
    private static async Task<(int Exit, string Output, string Error)> DockerAsync(string[] argv, CancellationToken ct,
        Func<Stream, CancellationToken, Task>? stdin = null, Func<Stream, CancellationToken, Task>? stdout = null,
        bool captureOutput = false)
    {
        var startInfo = new ProcessStartInfo("docker")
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
        startInfo.Environment["HOME"] = Path.GetTempPath();

        using var process = Process.Start(startInfo)!;
        try
        {
            // Bounded while reading: a build can print without end, and this process has 256 MB.
            var error = ReadTailAsync(process.StandardError, ct);
            var output = captureOutput ? ReadTailAsync(process.StandardOutput, ct) : DrainAsync();
            if (stdin is not null)
            {
                try
                {
                    await stdin(process.StandardInput.BaseStream, ct);
                }
                catch (IOException)
                {
                    // docker stopped reading: it failed, and stderr says why.
                }
                finally
                {
                    try { process.StandardInput.Close(); } catch (IOException) { /* already gone */ }
                }
            }
            var text = await output;
            await process.WaitForExitAsync(ct);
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
