using Dcms.SandboxRunner;
using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Sandbox;
using Dcms.Shared.Hosting;

// SR3 (#683): the only service that holds the container runtime. It runs untrusted site builds
// in sandbox containers of one fixed profile (SandboxOptions); a caller names a step and a
// package-manager command, never an image, mount, network or docker option. It holds no
// credentials -- no Vault, database, broker or storage -- and sits on `sandbox-api` with
// site-builder and the telemetry receivers only: that membership is its whole access control.
var builder = WebApplication.CreateBuilder(args);
builder.AddDcmsServiceDefaults("sandbox-runner", AuditProfile.Consumer);
// A site tree carries its images and fonts.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 512L * 1024 * 1024);
builder.Services.AddSingleton(SandboxOptions.FromEnvironment());
builder.Services.AddSingleton<IWorkspaceBackend, DockerBackend>();

var app = builder.Build();
app.UseDcmsProblemDetails();
app.MapDcmsDefaultEndpoints();
app.MapGet("/", () => Results.Ok(new { service = "sandbox-runner" }));

var workspaces = app.MapGroup("/workspaces");
workspaces.MapPost("/", (IWorkspaceBackend w, CancellationToken ct) => w.CreateAsync(ct));
workspaces.MapPut("/{id}/tree", (string id, HttpRequest request, IWorkspaceBackend w, CancellationToken ct) =>
    Guard(id, async () =>
    {
        try
        {
            await w.PutTreeAsync(id, request.Body, ct);
            return Results.NoContent();
        }
        catch (InvalidDataException e)
        {
            return Results.Problem(e.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }));
workspaces.MapPost("/{id}/run", (string id, SandboxRunRequest run, IWorkspaceBackend w, CancellationToken ct) =>
    Guard(id, async () => SandboxOptions.Invalid(run) is { } problem
        ? Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest)
        : Results.Ok(await w.RunAsync(id, run, ct))));
workspaces.MapGet("/{id}/dist", (string id, HttpContext http, IWorkspaceBackend w, CancellationToken ct) =>
    Guard(id, async () =>
    {
        // Streamed as docker makes it; a missing dist/ is known before the first byte.
        http.Response.ContentType = "application/x-tar";
        return await w.GetDistAsync(id, http.Response.Body, ct) ? Results.Empty : Results.NotFound();
    }));
workspaces.MapDelete("/{id}", (string id, IWorkspaceBackend w) => Guard(id, async () =>
{
    await w.DeleteAsync(id);
    return Results.NoContent();
}));

await app.RunAsync();

static async Task<IResult> Guard(string id, Func<Task<IResult>> action)
{
    if (!Workspaces.IsId(id))
    {
        return Results.NotFound();
    }
    try
    {
        return await action();
    }
    catch (WorkspaceNotFoundException)
    {
        return Results.NotFound();
    }
}
