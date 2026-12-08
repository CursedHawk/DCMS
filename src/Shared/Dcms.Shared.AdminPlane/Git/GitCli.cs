using System.Diagnostics;

namespace Dcms.AdminApi.Git;

/// <summary>
/// Runs <c>git</c> as a child process for the platform's own git work: sites' merges and
/// transplants, and the configuration repository (ADR 0044). The bot token, when there is one,
/// goes on every request as an Authorization header through the environment (GIT_CONFIG_*), so it
/// is in neither the process's arguments nor a saved remote — never in a URL: since Ubuntu's
/// libcurl 8.5.0-2ubuntu10.16, git takes a URL's credentials for a redirect it then follows
/// without them (2026-10-15). Forgejo reads a basic-auth username as the token when the password
/// is <c>x-oauth-basic</c>. Credential prompts are off, so a bad token fails fast.
/// </summary>
public sealed class GitCli(string? token)
{
    public readonly record struct Run(int ExitCode, string Stdout, string Stderr);

    /// <summary>Runs git in <paramref name="workDir"/> and returns stdout; a non-zero exit throws with stderr, token redacted.</summary>
    public async Task<string> RunAsync(string workDir, IReadOnlyDictionary<string, string>? env, CancellationToken ct, params string[] args)
    {
        var run = await RunRawAsync(workDir, env, ct, args);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {Redact(string.Join(' ', args))} failed ({run.ExitCode}): {Redact(run.Stderr)}");
        }
        return run.Stdout;
    }

    /// <summary>Like <see cref="RunAsync"/>, but returns the exit code and both streams instead of throwing.</summary>
    public async Task<Run> RunRawAsync(string workDir, IReadOnlyDictionary<string, string>? env, CancellationToken ct, params string[] args)
    {
        using var proc = Start(workDir, env, args, stdin: false);
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return new Run(proc.ExitCode, await stdout, await stderr);
    }

    /// <summary>Runs git with <paramref name="input"/> on stdin and returns stdout as bytes (file contents are not text).</summary>
    public async Task<byte[]> RunBytesAsync(string workDir, IReadOnlyDictionary<string, string>? env, byte[] input, CancellationToken ct,
        params string[] args)
    {
        using var proc = Start(workDir, env, args, stdin: true);
        using var stdout = new MemoryStream();
        var copy = proc.StandardOutput.BaseStream.CopyToAsync(stdout, ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.StandardInput.BaseStream.WriteAsync(input, ct);
        proc.StandardInput.Close();
        await copy;
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {Redact(string.Join(' ', args))} failed ({proc.ExitCode}): {Redact(await stderr)}");
        }
        return stdout.ToArray();
    }

    // Absolute, so a git planted earlier on PATH is never the one run (S4036).
    private static readonly string GitPath = File.Exists("/usr/local/bin/git") ? "/usr/local/bin/git" : "/usr/bin/git";

    private Process Start(string workDir, IReadOnlyDictionary<string, string>? env, string[] args, bool stdin)
    {
        var psi = new ProcessStartInfo(GitPath)
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = stdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (!string.IsNullOrEmpty(token))
        {
            var basic = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{token}:x-oauth-basic"));
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.extraHeader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basic}";
        }
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");
    }

    public string Redact(string s) => string.IsNullOrEmpty(token) ? s : s.Replace(token, "***");

    /// <summary>The environment naming who wrote a commit and who made it.</summary>
    public static Dictionary<string, string> CommitEnv(string authorName, string authorEmail, string committerName, string committerEmail) => new()
    {
        ["GIT_AUTHOR_NAME"] = authorName,
        ["GIT_AUTHOR_EMAIL"] = authorEmail,
        ["GIT_COMMITTER_NAME"] = committerName,
        ["GIT_COMMITTER_EMAIL"] = committerEmail,
    };

    /// <summary>A new empty folder under the system temp directory.</summary>
    public static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void TryDeleteDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            // git marks pack files read-only; clear the attribute so the recursive delete doesn't trip on them.
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Temp dir — a leaked clone is harmless and the OS reaps it.
        }
    }
}
