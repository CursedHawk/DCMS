using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.Functions.Build;
using Dcms.Plugins.Functions.Runtime;
using Dcms.PluginSdk.Runtime;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.Shared.Data.Functions;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.Functions.Deploy;

public sealed record DeploymentSummary(
    Guid Id, int Number, string CommitSha, string Status, string? Error,
    IReadOnlyList<string> Functions, DateTimeOffset CreatedAt, DateTimeOffset? ActivatedAt, string? ActivatedBy);

public sealed record RunSummary(
    Guid Id, string Function, int Deployment, string Trigger, string Status, int Attempts, string? Error,
    long DurationMs, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, string? RunBy = null);

public sealed record RunDetail(RunSummary Run, JsonElement? Input, JsonElement? Trigger, JsonElement? Result, string? Logs, int Calls, Guid CorrelationId, int Depth,
    JsonElement? Trace = null);

public sealed record RunPage(IReadOnlyList<RunSummary> Items, int Page, bool More);

/// <summary>What narrows the run history; every part optional, all of them together.</summary>
/// <param name="Function">One function, by its exact name.</param>
/// <param name="Search">Words that must all appear in the function's name, in any case; a file path works too.</param>
/// <param name="Text">A phrase anywhere in the run's error, log, input, result or trigger.</param>
/// <param name="Trigger">What started it: "test" (the editor, on the draft), "manual", "http", "row", "message", "schedule", ...</param>
/// <param name="From">Started at or after.</param>
/// <param name="To">Started before.</param>
/// <param name="Deployment">The deployment's number; 0 is the editor's draft.</param>
/// <param name="MinMs">Took at least this long.</param>
/// <param name="RunBy">Part of who ran it: a member's email or name, or an API key's name.</param>
public sealed record RunFilter(
    string? Function = null, string? Search = null, string? Text = null, string? Status = null, string? Trigger = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, int? Deployment = null, long? MinMs = null, string? RunBy = null);

/// <summary>
/// What a test or manual run tells the function started it (workbench W2): a row event, a
/// message, an HTTP call with its caller. Only the function's context changes: the run is still
/// a manual one, under the caller's permissions, and the broker trusts none of this.
/// </summary>
public sealed record RunSimulation(JsonObject? Trigger = null, JsonObject? Request = null, JsonObject? User = null)
{
    private static readonly HashSet<string> Kinds = ["manual", "http", "row", "relation", "app", "message", "schedule", "every", "event", "websocket", "job"];

    public RunSimulation Checked() =>
        Trigger is not null && !(Trigger["kind"] is JsonValue kind && kind.TryGetValue<string>(out var k) && Kinds.Contains(k))
            ? throw new ContractValidationException($"A simulated trigger's kind is one of {string.Join(", ", Kinds)}.")
            : this;
}

public sealed record DeploymentDetail(
    DeploymentSummary Deployment, IReadOnlyList<FunctionSpec> Functions, JsonElement? Diagnostics,
    IReadOnlyList<string> Permissions, IReadOnlyList<string> Packages);

/// <summary>Who could not deploy, and what they lack.</summary>
public sealed class DeployRefusedException(IReadOnlyList<string> missing)
    : Exception("Deploying needs every permission these functions use: " + string.Join(", ", missing) + ".")
{
    public IReadOnlyList<string> Missing { get; } = missing;
}

/// <summary>
/// An instance's repository and deployments (ADR 0029). Making a deployment live is definer's
/// rights: whoever deploys must hold every permission its functions use, and that set is frozen
/// on it, so a call at run time proceeds only while it is there. A rollback makes an older
/// deployment live again under the set it was vouched for, which the person rolling back must
/// hold too: nobody revives what they could not have deployed.
/// </summary>
public sealed partial class DeploymentService(
    FunctionsDbContext db, IPluginContext context, IHttpContextAccessor http, IAuthorizationService authz,
    PluginRegistry registry, FunctionRunner runner, RunQueue runs, Builder builder, PluginContextFactory contexts)
{
    /// <summary>What a new repository starts with: one function to call, and how to write more.</summary>
    public static readonly IReadOnlyDictionary<string, string> Starter = new Dictionary<string, string>
    {
        ["functions/hello.ts"] = """
            import { defineFunction } from "@dcms/functions";

            /** GET or POST /api/{this app's address}/fn/hello?name=… */
            export default defineFunction({
              description: "Says hello.",
              access: { http: ["public"] },
              handler(input: { name?: string }, ctx) {
                ctx.log.info("hello", input.name ?? "world");
                return { message: `Hello, ${input.name ?? "world"}!` };
              },
            });

            """,
        ["README.md"] = """
            # Functions

            Each `.ts` file in `functions/` is one function, named by its path there, which is also where it
            answers over HTTP: `functions/hello.ts` is `hello` (`/api/{app}/fn/hello`), and
            `functions/orders/total.ts` is `orders/total` (`/api/{app}/fn/orders/total`).
            It must `export default defineFunction({ ... })` from `"@dcms/functions"`, and may import other
            files of this repository: keep shared code outside `functions/`, in `lib/` for example.
            Over HTTP, its handler's input and return types are its API: the site's OpenAPI document and
            client say them, and a call whose input does not fit gets 400. `access.methods` says which
            HTTP methods it answers (GET and POST if it does not say).
            Merge into `release` to build; deploy the build from the app's Deployments.

            Functions may be C# too, beside TypeScript: a public class deriving from `Function<TIn, TOut>`,
            marked `[Function("name")]`, its triggers and uses as attributes (`[OnRow]`, `[Http]`,
            `[UsesTable]`, …). Its folder in `functions/` comes before its name, as for TypeScript:
            `[Function("refund")]` in `functions/orders/Refund.cs` is `orders/refund`.
            The editor's "New function" starts either.

            ## Develop on your machine

            Clone this repository (the console's Source control shows the URLs), then install the
            dcms command line from your console and sign in:

                curl -fsSL https://<your console>/downloads/install.sh | sh     # Linux, macOS
                irm https://<your console>/downloads/install.ps1 | iex          # Windows (PowerShell)
                dcms login --server https://<your console>
                dcms link && dcms sdk      # the SDK and editor config, in .dcms/
                dcms check                 # the server's build of your working tree
                dcms run hello --input '{"name":"Ada"}'
                dcms deploy                # merge main into release, build, deploy

            `release` is written by the platform only: push to `main`, and deploy from here or the console.

            """,
    };

    private Guid InstanceId => context.Instance?.InstanceId ?? throw new InvalidOperationException("No instance.");

    /// <summary>The instance's repository in this environment, created with the starter on first use.</summary>
    public Task<RepoInfo> RepoAsync(CancellationToken ct) =>
        context.Contracts.Get<IPluginRepos>().EnsureAsync(new RepoSetup("read", "edit", "deploy", Starter), ct);

    public async Task<IReadOnlyList<DeploymentSummary>> ListAsync(CancellationToken ct)
    {
        using var rls = Scope();
        var rows = await db.Deployments.AsNoTracking().Where(d => d.InstanceId == InstanceId)
            .OrderByDescending(d => d.Number).Take(50).ToListAsync(ct);
        return rows.Select(Summary).ToList();
    }

    public async Task<DeploymentDetail?> GetAsync(Guid id, CancellationToken ct)
    {
        using var rls = Scope();
        var row = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id && d.InstanceId == InstanceId, ct);
        if (row is null) return null;
        var functions = FunctionManifest.Deserialize(row.Manifest);
        return new DeploymentDetail(Summary(row), functions,
            row.Diagnostics is null ? null : JsonDocument.Parse(row.Diagnostics).RootElement.Clone(),
            row.Status == FunctionDeploymentStatus.Ready ? Required(functions) : row.VouchedPermissions, row.Packages);
    }

    /// <summary>Makes a built deployment live (deploy), or an earlier one again (rollback).</summary>
    public async Task<DeploymentSummary?> ActivateAsync(Guid id, CancellationToken ct)
    {
        // Where this environment leaves the app's code to deployments, they decide what is live too.
        if ((await context.Contracts.Get<IPluginRepos>().GetAsync(new RepoQuery(), ct))?.ReleaseManaged == true)
        {
            throw new ContractConflictException("This environment takes this app's functions from deployments: deploy them where they come from.");
        }
        using var rls = Scope();
        var target = await db.Deployments.FirstOrDefaultAsync(d => d.Id == id && d.InstanceId == InstanceId, ct);
        if (target is null) return null;
        if (target.Status == FunctionDeploymentStatus.Active) return Summary(target);
        if (target.Status is FunctionDeploymentStatus.Building or FunctionDeploymentStatus.Failed)
        {
            throw new ContractConflictException($"Deployment {target.Number} is {target.Status.ToString().ToLowerInvariant()}; only a built one can go live.");
        }

        var required = await VouchAsync(target);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var live = await db.Deployments.FirstOrDefaultAsync(d => d.InstanceId == InstanceId && d.Status == FunctionDeploymentStatus.Active, ct);
        if (live is not null)
        {
            live.Status = target.Number < live.Number ? FunctionDeploymentStatus.RolledBack : FunctionDeploymentStatus.Superseded;
            await db.SaveChangesAsync(ct);
        }
        if (target.Status == FunctionDeploymentStatus.Ready)
        {
            target.VouchedPermissions = [.. required];
        }
        target.Status = FunctionDeploymentStatus.Active;
        target.ActivatedAt = DateTimeOffset.UtcNow;
        target.ActivatedBy = context.Actor.Id?.ToString() ?? context.Actor.Key;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Summary(target);
    }

    /// <summary>Builds the release head again: after a failed build, or when the SDK it was checked against changed.</summary>
    public async Task<JobTicket> RebuildAsync(CancellationToken ct)
    {
        await RepoAsync(ct);
        var head = (await context.Contracts.Get<IPluginRepos>().HeadAsync(new RepoHeadQuery("release"), ct)).Sha
                   ?? throw new ContractConflictException("Nothing has been merged into release yet.");
        using var rls = Scope();
        // A job's dedupe key is permanent: counting this commit's builds lets a failed one be built again.
        var builds = await db.Deployments.CountAsync(d => d.InstanceId == InstanceId && d.CommitSha == head, ct);
        return await BuildJob.EnqueueAsync(context, InstanceId, head, context.Instance?.Slug, ct, attempt: builds);
    }

    /// <summary>
    /// Runs one function now with an input (the editor's Run): the live deployment, or a built one
    /// being tried before it goes live. Either way the caller must hold everything it was or would
    /// be vouched for, as deploying it takes.
    /// </summary>
    public async Task<RunOutcome> RunAsync(string function, JsonNode? input, Guid? deploymentId, CancellationToken ct, RunSimulation? simulate = null)
    {
        simulate = simulate?.Checked();
        FunctionDeployment? deployment;
        using (Scope())
        {
            deployment = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.InstanceId == InstanceId
                && (deploymentId == null ? d.Status == FunctionDeploymentStatus.Active : d.Id == deploymentId), ct);
        }
        if (deployment is null)
        {
            throw new ContractConflictException(deploymentId is null ? "Nothing is deployed yet." : $"There is no deployment {deploymentId}.");
        }
        if (deployment.Status is not (FunctionDeploymentStatus.Active or FunctionDeploymentStatus.Ready))
        {
            throw new ContractConflictException($"Deployment {deployment.Number} is {deployment.Status.ToString().ToLowerInvariant()}; only a built or live one runs.");
        }
        // The caller holds whatever the run may do: a manual run lends nobody the deployer's rights.
        var vouched = await VouchAsync(deployment);
        var target = RunTargets.Of(deployment, function, vouched) ?? throw RunTargets.NoSuchFunction(function);
        var outcome = await runner.RunAsync(target, input, new RunTrigger("manual"), ct,
            simulate?.Request, simulate?.User, simulatedTrigger: simulate?.Trigger);
        using (Scope())
        {
            await runs.RecordAsync(target, "manual", input, outcome, ct, Started(simulate), RunByMember());
        }
        return outcome;
    }

    /// <summary>The member running it from the editor (or the CLI, or the assistant on their behalf).</summary>
    private RunStarter? RunByMember()
    {
        var actor = http.HttpContext?.RequestServices.GetService<ICurrentActor>();
        var id = actor?.Id ?? context.Actor.Id;
        var display = actor?.Display ?? actor?.Key ?? context.Actor.Key ?? id?.ToString();
        return display is null ? null : new RunStarter(id, display);
    }

    /// <summary>What a run from the editor said started it, kept so a replay says the same.</summary>
    private static JsonObject Started(RunSimulation? simulate, bool test = false)
    {
        var detail = new JsonObject { ["simulated"] = simulate?.Trigger?["kind"]?.DeepClone() };
        if (test) detail["test"] = true;
        return detail;
    }

    public async Task<RunPage> RunsAsync(RunFilter filter, int page, CancellationToken ct)
    {
        const int size = 50;
        page = Math.Max(1, page);
        using var rls = Scope();
        // jsonb has no ILIKE: the text search reads the columns as text, in SQL; the rest composes on it.
        var text = string.IsNullOrWhiteSpace(filter.Text) ? null : Like(filter.Text);
        var source = text is null
            ? db.Runs
            : db.Runs.FromSql($"""
                SELECT * FROM functions.runs
                WHERE "Error" ILIKE {text} OR "Logs" ILIKE {text} OR "Input"::text ILIKE {text}
                   OR "Result"::text ILIKE {text} OR "TriggerDetail"::text ILIKE {text}
                """);
        var query = source.AsNoTracking().Where(r => r.InstanceId == InstanceId);
        if (!string.IsNullOrWhiteSpace(filter.Function)) query = query.Where(r => r.Function == filter.Function);
        foreach (var word in SearchWords(filter.Search))
        {
            var like = Like(word);
            query = query.Where(r => EF.Functions.ILike(r.Function, like, "\\"));
        }
        if (Enum.TryParse<FunctionRunStatus>(filter.Status, ignoreCase: true, out var wanted)) query = query.Where(r => r.Status == wanted);
        if (!string.IsNullOrWhiteSpace(filter.Trigger)) query = query.Where(r => r.TriggerKind == filter.Trigger);
        if (filter.From is { } from) query = query.Where(r => r.CreatedAt >= from);
        if (filter.To is { } to) query = query.Where(r => r.CreatedAt < to);
        if (filter.Deployment is { } number) query = query.Where(r => r.DeploymentNumber == number);
        if (filter.MinMs is { } ms) query = query.Where(r => r.DurationMs >= ms);
        if (!string.IsNullOrWhiteSpace(filter.RunBy))
        {
            var who = Like(filter.RunBy);
            query = query.Where(r => r.RunBy != null && EF.Functions.ILike(r.RunBy, who, "\\"));
        }
        var rows = await query.OrderByDescending(r => r.CreatedAt).Skip((page - 1) * size).Take(size + 1).ToListAsync(ct);
        return new RunPage(rows.Take(size).Select(RunSummaryOf).ToList(), page, rows.Count > size);
    }

    /// <summary>A contains-pattern for ILIKE, its own wildcards searched as themselves.</summary>
    private static string Like(string text) => $"%{text.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

    public async Task<RunDetail?> RunAsync(Guid id, CancellationToken ct)
    {
        using var rls = Scope();
        var r = await db.Runs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.InstanceId == InstanceId, ct);
        return r is null ? null : new RunDetail(RunSummaryOf(r), Json(r.Input), Json(r.TriggerDetail), Json(r.Result), r.Logs, r.Calls, r.CorrelationId, r.Depth, Json(r.Trace));
    }

    /// <summary>A name is its path under functions/, so "functions/Orders/Total.cs" searches as "Orders/Total".</summary>
    public static IEnumerable<string> SearchWords(string? search) =>
        (search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => FileParts().Replace(w, ""))
            .Where(w => w.Length > 0);

    [System.Text.RegularExpressions.GeneratedRegex(@"^/?functions/|\.(ts|cs|js)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex FileParts();

    private static RunSummary RunSummaryOf(FunctionRun r) => new(
        r.Id, r.Function, r.DeploymentNumber, r.TriggerKind, r.Status.ToString(), r.Attempts, r.Error, r.DurationMs, r.CreatedAt, r.FinishedAt, r.RunBy);

    private static JsonElement? Json(string? json) => json is null ? null : JsonDocument.Parse(json).RootElement.Clone();

    /// <param name="Specs">Each function as the build read it: what the editor's Functions panel shows.</param>
    /// <param name="Sizes">
    /// What each function ships, in bytes (ADR 0031): a TypeScript function's bundle, packages
    /// included; for C#, the build's assembly and its NuGet packages, which all its functions share.
    /// </param>
    public sealed record DraftCheck(bool Ok, IReadOnlyList<BuildJob.Diagnostic> Problems, IReadOnlyList<string> Functions, IReadOnlyList<string> Permissions,
        IReadOnlyList<FunctionSpec> Specs, IReadOnlyDictionary<string, long>? Sizes = null);

    /// <summary>Builds files (a draft, a branch) as a deployment would be built, without making one.</summary>
    public async Task<DraftCheck> CheckAsync(IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var built = await builder.BuildAsync(files, FunctionsPlugin.PackagesAllowed(context.Instance), ct);
        // Assemblies travel base64: three bytes in four characters.
        var dotnet = built.Bundles.Where(b => b.Key == BuildOutput.DotnetAssembly || b.Key.StartsWith(BuildOutput.NuGetPrefix, StringComparison.Ordinal))
            .Sum(b => b.Value.Length * 3L / 4);
        var sizes = built.Functions.ToDictionary(f => f.Name,
            f => f.Runtime == FunctionManifest.Dotnet ? dotnet : System.Text.Encoding.UTF8.GetByteCount(built.Bundles[f.Name]));
        return new DraftCheck(built.Ok, built.Diagnostics, built.Functions.Select(f => f.Name).ToList(), built.Ok ? Required(built.Functions) : [], built.Functions,
            sizes);
    }

    /// <summary>
    /// Builds files and runs one function of them now (the editor's and the assistant's test):
    /// for real, under the caller's permissions, which must cover everything the code uses, as
    /// deploying it would. Nothing is deployed and the run is not in the history.
    /// </summary>
    public async Task<RunOutcome> TestAsync(IReadOnlyDictionary<string, string> files, string function, JsonNode? input, CancellationToken ct,
        RunSimulation? simulate = null)
    {
        simulate = simulate?.Checked();
        var built = await builder.BuildAsync(files, FunctionsPlugin.PackagesAllowed(context.Instance), ct);
        if (!built.Ok)
        {
            throw new ContractValidationException("It does not build: " + string.Join("; ",
                built.Diagnostics.Take(5).Select(d => d.File is null ? d.Message : $"{d.File}:{d.Line}: {d.Message}")));
        }
        var draft = new FunctionDeployment
        {
            Id = Guid.NewGuid(),
            TenantId = context.TenantId,
            EnvironmentId = context.EnvironmentId,
            InstanceId = InstanceId,
            Number = 0,
            CommitSha = "draft",
            Status = FunctionDeploymentStatus.Ready,
            Manifest = FunctionManifest.Serialize(built.Functions),
            Bundles = JsonSerializer.Serialize(built.Bundles),
        };
        var vouched = await VouchAsync(draft);
        var target = RunTargets.Of(draft, function, vouched) ?? throw RunTargets.NoSuchFunction(function);
        var outcome = await runner.RunAsync(target, input, new RunTrigger("manual", new JsonObject { ["test"] = true }), ct,
            simulate?.Request, simulate?.User, simulatedTrigger: simulate?.Trigger);
        // Kept with the history as an editor's test of the draft: deployment 0, trigger "test".
        using (Scope())
        {
            await runs.RecordAsync(target, "test", input, outcome, ct, Started(simulate, test: true), RunByMember());
        }
        return outcome;
    }

    /// <summary>The latest build waiting to go live, or a deployment by number.</summary>
    public async Task<Guid?> FindAsync(int? number, CancellationToken ct)
    {
        using var rls = Scope();
        var query = db.Deployments.AsNoTracking().Where(d => d.InstanceId == InstanceId);
        query = number is { } n ? query.Where(d => d.Number == n) : query.Where(d => d.Status == FunctionDeploymentStatus.Ready);
        return await query.OrderByDescending(d => d.Number).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>What making <paramref name="target"/> live needs, if the caller holds all of it (definer's rights).</summary>
    private async Task<List<string>> VouchAsync(FunctionDeployment target)
    {
        var required = target.Status == FunctionDeploymentStatus.Ready
            ? Required(FunctionManifest.Deserialize(target.Manifest))
            : target.VouchedPermissions;
        var instances = (await contexts.EnabledInstancesAsync(context.TenantId, http.HttpContext?.RequestAborted ?? default))
            .Select(i => (i.PluginId, i.Slug));
        var (vouched, missing) = await FunctionManifest.Vouch(required, instances,
            async permission => (await authz.AuthorizeAsync(http.HttpContext!.User, null, new PermissionRequirement(permission))).Succeeded);
        return missing.Count > 0 ? throw new DeployRefusedException(missing) : vouched;
    }

    /// <summary>Everything the functions use, contract operations included.</summary>
    private List<string> Required(IReadOnlyList<FunctionSpec> functions) =>
        Required(registry, functions, context.Instance?.Slug ?? throw new InvalidOperationException("No instance."));

    public static List<string> Required(PluginRegistry registry, IReadOnlyList<FunctionSpec> functions, string slug) =>
        [.. FunctionManifest.RequiredPermissions(functions, slug)
            .Concat(functions.SelectMany(f => f.Uses.Contracts).SelectMany(c => HostCalls.ContractPermissions(registry, c)))
            .Distinct().Order(StringComparer.Ordinal)];

    private IDisposable Scope() => RlsScope.Environment(context.TenantId, context.EnvironmentId);

    private static DeploymentSummary Summary(FunctionDeployment d) => new(
        d.Id, d.Number, d.CommitSha, d.Status.ToString(), d.Error,
        FunctionManifest.Deserialize(d.Manifest).Select(f => f.Name).ToList(),
        d.CreatedAt, d.ActivatedAt, d.ActivatedBy);
}
