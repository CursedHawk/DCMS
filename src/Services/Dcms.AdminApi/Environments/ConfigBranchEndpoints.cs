using Dcms.AdminApi.Environments.Config;
using Dcms.AdminApi.Tenancy;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC4.3: the configuration repository's branches, as the current environment sees them --
/// whose each is (an environment's own, or anyone's), whether its head passed its check, and whether
/// this environment takes deployments from it.
/// </summary>
public static class ConfigBranchEndpoints
{
    public static IEndpointRouteBuilder MapConfigBranchEndpoints(this IEndpointRouteBuilder routes)
    {
        // ADR 0045: each route on one solution's repository and pipeline (main when absent).
        var app = routes.MapGroup("").AddEndpointFilter<EnvironmentMigrationEndpoints.MigrationRefusals>();
        app.MapGet("/api/admin/environments/branches", async (
            Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, ConfigRepository repository, CancellationToken ct) =>
        {
            var current = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, solution, ct);
            if (current.HeadCommit is null || !repository.Enabled) return Results.Ok(Array.Empty<object>());
            var fullName = await migrator.RepoNameAsync(current, ct);
            var all = await environments.ListAsync(current.TenantId, ct);
            await using var git = repository.Open(fullName);
            var items = new List<object>();
            foreach (var (name, head) in (await git.ListRefsAsync("heads", ct)).OrderBy(b => b.Key, StringComparer.Ordinal))
            {
                var owner = all.FirstOrDefault(e => e.HeadCommit is not null && e.BranchName == name);
                items.Add(new
                {
                    name, head,
                    environment = owner?.Name,
                    check = owner is null ? await repository.CheckAsync(fullName, head, ct) : null,
                    deploysHere = owner is null && BranchPatterns.Matches(current.BranchSources, name),
                    autoDeploys = BranchPatterns.Matches(current.AutoDeployFrom, owner?.Name ?? name),
                    // Part 2: the environment previewing this branch, when it has one.
                    preview = owner is null ? all.FirstOrDefault(e => e.Purpose == EnvironmentPurpose.Feature
                        && e.Name == PreviewNames.NameOf(PreviewNames.KeyOf(current.Solution, name)))?.Name : null,
                });
            }
            return Results.Ok(items);
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("environments.branches", "The configuration repository's branches: whose each is, whether its head passed its check, and whether this environment deploys from it.", CliRisk.Read, crossEnvironment: true);

        // GC4.3: a deploy request -- a pull request from the source's branch into this environment's.
        app.MapPost("/api/admin/environments/deploy-requests", async (
            DeployRequestBody body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator,
            ConfigRepository repository, CurrentUser me, CancellationToken ct) =>
        {
            if (await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, body.Solution, ct) is not { HeadCommit: not null } target)
                return Results.Conflict(new { error = "environments.errors.notInGit" });
            TenantEnvironment? source;
            try
            {
                source = body.Branch is { Length: > 0 } branch ? await migrator.BranchSourceAsync(target, branch, ct)
                    : target.PromotesFrom.Contains(body.From ?? Guid.Empty) && await environments.GetAsync(target.TenantId, body.From!.Value, ct) is { } from
                      && from.Lane == target.Lane
                        ? await migrator.SolutionViewAsync(from, body.Solution, ct) : null;
            }
            catch (EnvironmentMigrationException ex)
            {
                return Results.Conflict(new { error = ex.Key, detail = ex.Detail });
            }
            if (source?.HeadCommit is null) return Results.BadRequest(new { error = "This environment does not receive deployments from that one." });
            var pending = await migrator.PendingAsync(target, source, ct);
            if (pending.Count == 0) return Results.Conflict(new { error = "environments.errors.migrationNotPending" });
            var fullName = await migrator.RepoNameAsync(target, ct);
            var lines = string.Join("\n", pending.Select(p => $"- {p.Migration.Name} ({p.Migration.CommitSha?[..12]})"));
            var request = await repository.OpenDeployRequestAsync(fullName, source.BranchName, target.BranchName,
                body.Title is { Length: > 0 } title ? title : $"Deploy {source.Name} into {target.Name}",
                $"{lines}\n\nRequested by {me.Email}. Approve here; DCMS deploys it once {target.RequiredApprovals} approval(s) are in.", ct);
            return request is null ? Results.Problem("The deploy request could not be opened.")
                : Results.Ok(new { number = request.Number, url = request.HtmlUrl, head = request.Head?.Sha });
        }).RequirePermission(PlatformPermissions.EnvironmentsCommit)
          .AuditExempt("Opens a pull request in the configuration repository; nothing of the workspace changes.")
          .Cli("environments.request-deploy", "Opens a deploy request into this environment: a pull request others approve before it deploys.", CliRisk.Safe, crossEnvironment: true);

        // GC4.3: approving is done here, as a member who may deploy into this environment; the
        // platform records it on the request's current head (a later push needs approving again).
        app.MapPost("/api/admin/environments/deploy-requests/{number:long}/approve", async (
            long number, Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, ConfigRepository repository,
            CurrentUser me, CancellationToken ct) =>
        {
            if (me.UserId is not { } userId) return Results.Unauthorized();
            if (await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, solution, ct) is not { HeadCommit: not null } target) return Results.NotFound();
            var fullName = await migrator.RepoNameAsync(target, ct);
            var request = (await repository.DeployRequestsAsync(fullName, target.BranchName, ct)).FirstOrDefault(p => p.Number == number);
            if (request?.Head?.Ref is not { } from || request.Head.Sha is not { } head) return Results.NotFound();
            await repository.ApproveAsync(fullName, from, target.BranchName, head, userId, me.Email ?? userId.ToString(), ct);
            return Results.Ok(new { number, head, approvals = (await repository.ApproversAsync(fullName, from, target.BranchName, head, ct)).Count });
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .AuditExempt("Records the approval on the pull request; the deployment it allows is audited when it runs.")
          .Cli("environments.approve-deploy", "Approves a deploy request into this environment, at its current head.", CliRisk.Dangerous, humanOnly: true, crossEnvironment: true);

        app.MapGet("/api/admin/environments/deploy-requests", async (
            Guid? solution, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, ConfigRepository repository, CancellationToken ct) =>
        {
            if (await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, solution, ct) is not { HeadCommit: not null } target) return Results.Ok(Array.Empty<object>());
            var fullName = await migrator.RepoNameAsync(target, ct);
            var items = new List<object>();
            foreach (var request in await repository.DeployRequestsAsync(fullName, target.BranchName, ct))
            {
                var approvers = request.Head?.Sha is { } head && request.Head.Ref is { } from
                    ? await repository.ApproversAsync(fullName, from, target.BranchName, head, ct) : [];
                items.Add(new
                {
                    number = request.Number, title = request.Title, url = request.HtmlUrl, from = request.Head?.Ref, head = request.Head?.Sha,
                    approvals = approvers.Count, required = target.RequiredApprovals,
                });
            }
            return Results.Ok(items);
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("environments.deploy-requests", "The open deploy requests into this environment, with their approvals so far.", CliRisk.Read, crossEnvironment: true);

        // Part 2: a working tree checked as a push would be, and what it changes against this environment (dcms config validate / diff).
        app.MapPost("/api/admin/config/check", async (
            CheckBody body, ITenantContext tenant, EnvironmentStore environments, EnvironmentMigrator migrator, CancellationToken ct) =>
        {
            if (body.Files is not { Count: > 0 and <= 5000 } given) return Results.BadRequest(new { error = "Send 1–5000 files, each path to base64 content." });
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            long total = 0;
            foreach (var (path, content) in given)
            {
                if (path.Length is 0 or > 400 || path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal) || path.Contains('\\'))
                    return Results.BadRequest(new { error = $"Not a repository path: {path}" });
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(content ?? "");
                }
                catch (FormatException)
                {
                    return Results.BadRequest(new { error = $"Not base64: {path}" });
                }
                if ((total += bytes.Length) > 20 * 1024 * 1024) return Results.BadRequest(new { error = "At most 20 MB of files." });
                files[path] = bytes;
            }
            var current = await EnvironmentMigrationEndpoints.CurrentAsync(environments, migrator, tenant, body.Solution, ct);
            var (problems, changes) = await migrator.CheckFilesAsync(current, files, ct);
            return Results.Ok(new { valid = problems.Count == 0, problems, changes = changes.Select(c => EnvironmentMigrationEndpoints.View(c)) });
        }).RequirePermission(PlatformPermissions.EnvironmentsCommit)
          .AuditExempt("Reads the files it is sent and this environment's branch; nothing changes.")
          .Cli("config.check", "Checks a configuration working tree as a push would be checked, and what it changes against this environment's branch.", CliRisk.Read, crossEnvironment: true);

        return routes;
    }

    private sealed record CheckBody(Dictionary<string, string?>? Files, Guid? Solution = null);

    private sealed record DeployRequestBody(Guid? From, string? Branch, string? Title, Guid? Solution = null);
}
