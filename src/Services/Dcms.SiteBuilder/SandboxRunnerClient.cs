using System.Net;
using Dcms.Shared.Contracts.Sandbox;

namespace Dcms.SiteBuilder;

/// <summary>
/// sandbox-runner's API (SR3, #683; contract in <see cref="SandboxWorkspace"/>'s file). Mode B
/// builds run there; this service holds no container runtime and no Docker API of any kind.
/// </summary>
public sealed class SandboxRunnerClient(HttpClient http)
{
    public const string Name = "sandbox-runner";

    /// <summary><c>DCMS_SANDBOX_RUNNER_URL</c>, e.g. http://sandbox-runner:8080. Unset: builds run
    /// unsandboxed (dev), or refuse to run when DCMS_BUILD_REQUIRE_SANDBOX=true (production).</summary>
    public static Uri? BaseAddress { get; } =
        Environment.GetEnvironmentVariable("DCMS_SANDBOX_RUNNER_URL") is { Length: > 0 } url ? new Uri(url) : null;

    public async Task<SandboxWorkspace> CreateAsync(CancellationToken ct)
    {
        using var response = await http.PostAsync("workspaces", null, ct);
        await EnsureAsync(response, "create a workspace", ct);
        return (await response.Content.ReadFromJsonAsync<SandboxWorkspace>(ct))!;
    }

    public async Task PutTreeAsync(string id, string root, CancellationToken ct)
    {
        using var content = new TreeContent(root);
        using var response = await http.PutAsync($"workspaces/{id}/tree", content, ct);
        await EnsureAsync(response, "copy the site in", ct);
    }

    public async Task<SandboxRunResult> RunAsync(string id, SandboxRunRequest run, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"workspaces/{id}/run", run, ct);
        await EnsureAsync(response, "run a step", ct);
        return (await response.Content.ReadFromJsonAsync<SandboxRunResult>(ct))!;
    }

    /// <summary>Extracts dist/ into <paramref name="destination"/>; false when the build made none.</summary>
    public async Task<bool> GetDistAsync(string id, string destination, CancellationToken ct)
    {
        using var response = await http.GetAsync($"workspaces/{id}/dist", HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        await EnsureAsync(response, "copy dist/ out", ct);
        await using var tar = await response.Content.ReadAsStreamAsync(ct);
        await SandboxTar.ExtractFilesAsync(tar, destination, ct);
        Directory.CreateDirectory(destination);
        return true;
    }

    public async Task DeleteAsync(string id)
    {
        // Not the build's token: a cancelled build still removes what it made.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var response = await http.DeleteAsync($"workspaces/{id}", cts.Token);
        await EnsureAsync(response, "remove the workspace", cts.Token);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException(
                $"The build sandbox could not {what}: {(int)response.StatusCode} {body[..Math.Min(body.Length, 500)]}");
        }
    }

    /// <summary>The work tree as a tar, written straight into the request body.</summary>
    private sealed class TreeContent : HttpContent
    {
        private readonly string _root;

        public TreeContent(string root)
        {
            _root = root;
            Headers.ContentType = new("application/x-tar");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct) =>
            SandboxTar.WriteAsync(_root, stream, ct);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
