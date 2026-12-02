using System.Text.Json.Serialization;

namespace Dcms.Shared.Contracts.Sandbox;

// sandbox-runner's HTTP API (SR3, #683). The runner alone holds the container runtime; a caller
// names a step and a package-manager command, never an image, mount, network or option.
//
//   POST   /workspaces              -> SandboxWorkspace     a fresh /work volume
//   PUT    /workspaces/{id}/tree    application/x-tar       the source tree, copied in
//   POST   /workspaces/{id}/run     SandboxRunRequest -> SandboxRunResult
//   GET    /workspaces/{id}/dist    application/x-tar, 404 when the build made none
//   DELETE /workspaces/{id}

[JsonConverter(typeof(JsonStringEnumConverter<SandboxStep>))]
public enum SandboxStep
{
    /// <summary>Fetches dependencies: network, lifecycle scripts off.</summary>
    Install,
    /// <summary>Runs the site's own build: no network.</summary>
    Build,
}

public sealed record SandboxWorkspace(string Id, string Image, string? Runtime);

public sealed record SandboxRunRequest(SandboxStep Step, IReadOnlyList<string> Command, int TimeoutSeconds);

public sealed record SandboxRunResult(int ExitCode, string Output, bool TimedOut);
