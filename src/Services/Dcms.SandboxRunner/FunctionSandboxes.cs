using System.Collections.Concurrent;

namespace Dcms.SandboxRunner;

/// <summary>
/// One function sandbox per tenant environment (ADR 0041), started when script-runner asks for it
/// and gone when its agent has been idle long enough (it exits, and <c>--rm</c> removes it).
/// </summary>
public sealed class FunctionSandboxes(SandboxOptions options, ILogger<FunctionSandboxes> logger)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _starting = new(StringComparer.Ordinal);

    // What a current sandbox looks like to `docker inspect`: its image and its runtime (runc when
    // none is named). A host given runsc-fn after the deploy keeps its image, so the runtime counts too.
    private const string Shape = "{{.Config.Image}} {{.HostConfig.Runtime}}";
    private string Current => $"{options.FunctionImage} {(string.IsNullOrEmpty(options.FunctionRuntime) ? "runc" : options.FunctionRuntime)}";

    /// <summary>
    /// Running on the current image and runtime, at <paramref name="size"/>, when this returns; its
    /// agent may still be binding its socket. A sandbox of another size is started again at this one.
    /// </summary>
    public async Task EnsureAsync(string key, SandboxOptions.FunctionSize size, CancellationToken ct)
    {
        var name = SandboxOptions.FunctionContainerName(key);
        var gate = _starting.GetOrAdd(key, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            var (exit, state, _) = await DockerBackend.DockerAsync(
                ["container", "inspect", "--format", "{{.State.Running}} " + Shape + " {{.HostConfig.Memory}} {{.HostConfig.NanoCpus}}", name], ct, captureOutput: true);
            if (exit == 0 && state.Trim() == $"true {Current} {size.Inspected}")
            {
                return;
            }
            // shortcut: no cap on how many sandboxes run at once; each is memory-limited and exits when idle. Add an LRU stop when tenants outgrow the box.
            // An agent that has just exited leaves its container to --rm, and `rm -f` returns at once
            // while that removal is under way: the name is taken for a moment longer (a 500 on dev).
            for (var attempt = 1; ; attempt++)
            {
                await DockerBackend.DockerAsync(["rm", "-f", name], ct);
                var (started, _, error) = await DockerBackend.DockerAsync([.. options.FunctionArgv(key, size)], ct);
                if (started == 0)
                {
                    break;
                }
                if (attempt >= 20 || !error.Contains("is already in use", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"The function sandbox did not start: {error}");
                }
                await Task.Delay(100, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// At start-up: sandboxes on another image or runtime (the deploy before this one, or a host
    /// given gVisor since) are removed; the next run starts a current one.
    /// </summary>
    public async Task RemoveStaleAsync()
    {
        var (exit, ids, error) = await DockerBackend.DockerAsync(
            ["ps", "-aq", "--filter", "label=" + SandboxOptions.FunctionLabel], CancellationToken.None, captureOutput: true);
        var names = ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (exit != 0 || names.Length == 0)
        {
            if (exit != 0) logger.LogWarning("Listing function sandboxes failed: {Error}", error);
            return;
        }
        (exit, var shapes, error) = await DockerBackend.DockerAsync(
            ["container", "inspect", "--format", "{{.Name}} " + Shape, .. names], CancellationToken.None, captureOutput: true);
        foreach (var line in shapes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length == 2 && parts[1] != Current)
            {
                await DockerBackend.DockerAsync(["rm", "-f", parts[0].TrimStart('/')], CancellationToken.None);
            }
        }
    }
}
