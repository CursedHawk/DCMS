using System.Collections.Concurrent;

namespace Dcms.SandboxRunner;

/// <summary>
/// One function sandbox per tenant environment (ADR 0041), started when script-runner asks for it
/// and gone when its agent has been idle long enough (it exits, and <c>--rm</c> removes it).
/// </summary>
public sealed class FunctionSandboxes(SandboxOptions options, ILogger<FunctionSandboxes> logger)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _starting = new(StringComparer.Ordinal);

    /// <summary>Running on the current image when this returns; its agent may still be binding its socket.</summary>
    public async Task EnsureAsync(string key, CancellationToken ct)
    {
        var name = SandboxOptions.FunctionContainerName(key);
        var gate = _starting.GetOrAdd(key, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            var (exit, state, _) = await DockerBackend.DockerAsync(
                ["container", "inspect", "--format", "{{.State.Running}} {{.Config.Image}}", name], ct, captureOutput: true);
            if (exit == 0 && state.Trim() == $"true {options.FunctionImage}")
            {
                return;
            }
            // shortcut: no cap on how many sandboxes run at once; each is memory-limited and exits when idle. Add an LRU stop when tenants outgrow the box.
            await DockerBackend.DockerAsync(["rm", "-f", name], ct);
            var (started, _, error) = await DockerBackend.DockerAsync([.. options.FunctionArgv(key)], ct);
            if (started != 0)
            {
                throw new InvalidOperationException($"The function sandbox did not start: {error}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>At start-up: sandboxes still on another image (the deploy before this one) are removed; the next run starts a current one.</summary>
    public async Task RemoveStaleAsync()
    {
        var (exit, list, error) = await DockerBackend.DockerAsync(
            ["ps", "-a", "--filter", "label=" + SandboxOptions.FunctionLabel, "--format", "{{.Names}} {{.Image}}"], CancellationToken.None, captureOutput: true);
        if (exit != 0)
        {
            logger.LogWarning("Listing function sandboxes failed: {Error}", error);
            return;
        }
        foreach (var line in list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length == 2 && parts[1] != options.FunctionImage)
            {
                await DockerBackend.DockerAsync(["rm", "-f", parts[0]], CancellationToken.None);
            }
        }
    }
}
