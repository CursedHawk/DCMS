using System.CommandLine;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Dcms.Cli;

/// <summary>
/// ADR 0044 GC4.6: the workspace's configuration from the desktop. The configuration repository is
/// plain git (clone it, branch, push); these commands are the server's half: what an environment
/// has not committed yet, committing it, and deploying a branch or environment into another.
/// ADR 0045: each works on one solution with <c>--solution</c>, main (the configuration repository) without.
/// </summary>
internal sealed partial class Commands
{
    private static readonly Option<string?> SolutionOption = new("--solution", "-s") { Description = "The solution to work on, by name (default: main)." };

    /// <summary>The solution named by <see cref="SolutionOption"/> as listed here; null for main.</summary>
    private async Task<JsonNode?> SolutionAsync(ParseResult r, string tenant, string? environment, CancellationToken ct)
    {
        if (r.GetValue(SolutionOption) is not { } name || name == "main") return null;
        var list = (await api.CallInAsync("/api/admin/solutions", tenant, environment, null, null, ct))?["solutions"]?.AsArray() ?? [];
        return list.FirstOrDefault(s => Api.Str(s?["uniqueName"]) == name) ?? throw new CliException($"No solution called {name}. See: dcms config solutions");
    }

    private static string Scoped(string path, JsonNode? solution) =>
        solution is null ? path : $"{path}{(path.Contains('?') ? '&' : '?')}solution={Api.Str(solution["id"])}";

    /// <summary>The working tree's files (tracked and new, not ignored), sent to be checked against this environment.</summary>
    private async Task<JsonNode?> CheckTreeAsync(ParseResult r, string? directory, CancellationToken ct)
    {
        var dir = Path.GetFullPath(directory ?? ".");
        var list = new ProcessStartInfo("git", ["-C", dir, "ls-files", "-z", "--cached", "--others", "--exclude-standard"]) // NOSONAR: the user's own git, wherever they installed it
        {
            UseShellExecute = false, RedirectStandardOutput = true,
        };
        using var git = Process.Start(list)!;
        var listed = await git.StandardOutput.ReadToEndAsync(ct);
        await git.WaitForExitAsync(ct);
        if (git.ExitCode != 0) throw new CliException($"{dir} is not a git working tree. Clone one with: dcms config clone");
        var files = new JsonObject();
        foreach (var path in listed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, path);
            if (File.Exists(full)) files[path] = Convert.ToBase64String(await File.ReadAllBytesAsync(full, ct));
        }
        var (tenant, environment) = Scope(r);
        var solution = await SolutionAsync(r, tenant, environment, ct);
        return await api.CallInAsync("/api/admin/config/check", tenant, environment,
            new JsonObject { ["files"] = files, ["solution"] = solution?["id"]?.DeepClone() }, HttpMethod.Post, ct);
    }

    private void AddConfigCommands(RootCommand root)
    {
        var group = new Command("config", "The workspace's configuration in git: clone, status, commit, branches, deploy; per solution with --solution.");
        root.Subcommands.Add(group);

        Add(group, new Command("solutions", "The workspace's solutions, each's repository, and whether it is installed in this environment.") { WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var listed = await api.CallInAsync("/api/admin/solutions", tenant, environment, null, null, ct);
                var preferred = Api.Str(listed?["preferred"]);
                foreach (var s in listed?["solutions"]?.AsArray() ?? [])
                {
                    var mark = (Api.Str(s?["id"]) == preferred || preferred is null && s?["isMain"]?.GetValue<bool>() == true) ? "preferred" : "";
                    var here = s?["installedHere"]?.GetValue<bool>() == true ? "installed" : "-";
                    stdout.WriteLine($"{Api.Str(s?["uniqueName"]),-24} {Api.Str(s?["repository"]) ?? "",-40} {here,-10} {mark}");
                }
                return 0;
            });

        var into = new Argument<string?>("directory") { Description = "Where to clone it (default: <workspace>-<repository>).", Arity = ArgumentArity.ZeroOrOne };
        var ssh = new Option<bool>("--ssh") { Description = "Clone over SSH, with your own key." };
        var lane = new Option<string?>("--lane") { Description = "The service line whose repository to clone (default: the main one)." };
        Add(group, new Command("clone", "Clone a service line's configuration repository (each has its own), or a solution's.") { into, ssh, lane, SolutionOption, WorkspaceOption }, async (r, ct) =>
        {
            var (tenant, _) = Scope(r);
            var plan = await api.CallInAsync("/api/admin/environments/git/convert", tenant, null, null, null, ct);
            var key = r.GetValue(ssh) ? "sshUrl" : "cloneUrl";
            var lanes = plan?["lanes"]?.AsArray() ?? [];
            var chosen = r.GetValue(lane) is { } named
                ? lanes.FirstOrDefault(l => string.Equals(Api.Str(l?["name"]), named, StringComparison.OrdinalIgnoreCase))
                  ?? throw new CliException($"The workspace has no service line named {named}: {string.Join(", ", lanes.Select(l => Api.Str(l?["name"])))}.")
                : lanes.FirstOrDefault(l => l?["main"]?.GetValue<bool>() == true);
            var url = Api.Str(chosen?[key]) ?? Api.Str(plan?[key])
                      ?? throw new CliException("This workspace's configuration is not in git yet.");
            var repoName = (Api.Str(chosen?["repository"]) ?? Api.Str(plan?["repository"]) ?? "configuration").Split('/')[^1];
            var solution = await SolutionAsync(r, tenant, null, ct);
            // A solution's repository sits beside the configuration repository, in the workspace's org.
            if (solution is not null && Api.Str(plan?["repository"]) is { } config && Api.Str(solution["repository"]) is { } repo) url = url.Replace(config, repo);
            var dir = r.GetValue(into) ?? $"{tenant}-{Api.Str(solution?["uniqueName"]) ?? repoName}";
            using var git = Process.Start(new ProcessStartInfo("git", ["clone", url, dir]) { UseShellExecute = false })!; // NOSONAR: the user's own git, wherever they installed it
            await git.WaitForExitAsync(ct);
            if (git.ExitCode == 0) stdout.WriteLine($"Cloned into {dir}. Environment branches take only the platform's pushes: work on a branch of your own.");
            return git.ExitCode;
        });

        Add(group, new Command("status", "What this environment changed and has not committed.") { SolutionOption, WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var solution = await SolutionAsync(r, tenant, environment, ct);
            var changes = (await api.CallInAsync(Scoped("/api/admin/environments/changes", solution), tenant, environment, null, null, ct))?.AsArray() ?? [];
            foreach (var c in changes) stdout.WriteLine($"{Api.Str(c?["op"]) ?? "change",-8} {Api.Str(c?["kind"]),-18} {Api.Str(c?["key"])}");
            stdout.WriteLine(changes.Count == 0 ? "Nothing to commit." : $"{changes.Count} uncommitted. Next: dcms config commit -m \"...\"");
            return 0;
        });

        // Part 2: a working tree checked before it is pushed, and what it would change here.
        var tree = new Argument<string?>("directory") { Description = "The working tree (default: the current directory).", Arity = ArgumentArity.ZeroOrOne };
        Add(group, new Command("validate", "Check a cloned configuration working tree as a push would be checked.") { tree, SolutionOption, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var checkedTree = await CheckTreeAsync(r, r.GetValue(tree), ct);
                var problems = checkedTree?["problems"]?.AsArray() ?? [];
                foreach (var p in problems) stdout.WriteLine(Api.Str(p));
                stdout.WriteLine(problems.Count == 0 ? "The configuration is valid." : $"{problems.Count} problem(s).");
                return problems.Count == 0 ? 0 : 1;
            });
        Add(group, new Command("diff", "What a cloned working tree changes against this environment's branch, item by item.") { tree, SolutionOption, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var checkedTree = await CheckTreeAsync(r, r.GetValue(tree), ct);
                if (checkedTree?["problems"]?.AsArray() is { Count: > 0 } problems)
                {
                    foreach (var p in problems) stdout.WriteLine(Api.Str(p));
                    return 1;
                }
                var changes = checkedTree?["changes"]?.AsArray() ?? [];
                foreach (var c in changes) stdout.WriteLine($"{Api.Str(c?["op"]) ?? "change",-8} {Api.Str(c?["kind"]),-18} {Api.Str(c?["key"])}");
                stdout.WriteLine(changes.Count == 0 ? "No changes against this environment." : $"{changes.Count} change(s).");
                return 0;
            });

        var message = new Option<string>("--message", "-m") { Description = "What the commit does.", Required = true };
        Add(group, new Command("commit", "Commit what this environment changed, onto its branch.") { message, SolutionOption, WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var solution = await SolutionAsync(r, tenant, environment, ct);
            var queued = await api.CallInAsync("/api/admin/environments/migrations", tenant, environment,
                new JsonObject { ["name"] = r.GetValue(message), ["solution"] = solution?["id"]?.DeepClone() }, HttpMethod.Post, ct);
            // A commit writes git, so the server runs it as a job (ADR 0045 part 2): wait for it.
            var job = await api.WaitJobAsync(Api.Str(queued?["jobId"])!, tenant, environment, ct);
            stdout.WriteLine(Api.Str(job?["result"]?["commit"]) is { } sha ? $"Committed {sha[..Math.Min(12, sha.Length)]}." : "Committed.");
            return 0;
        });

        Add(group, new Command("branches", "The configuration branches, each's check, and which this environment takes from.") { SolutionOption, WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var solution = await SolutionAsync(r, tenant, environment, ct);
            foreach (var b in (await api.CallInAsync(Scoped("/api/admin/environments/branches", solution), tenant, environment, null, null, ct))?.AsArray() ?? [])
            {
                var mark = b?["deploysHere"]?.GetValue<bool>() == true ? (b["autoDeploys"]?.GetValue<bool>() == true ? "auto" : "takes") : "";
                stdout.WriteLine($"{Api.Str(b?["name"]),-32} {Api.Str(b?["head"])?[..Math.Min(12, Api.Str(b?["head"])?.Length ?? 0)],-12} {Api.Str(b?["check"]) ?? "-",-8} {Api.Str(b?["environment"]) ?? "",-16} {mark}");
            }
            return 0;
        });

        var from = new Option<string?>("--from") { Description = "The environment to deploy from (its name)." };
        var branch = new Option<string?>("--branch") { Description = "Or a configuration branch to deploy from." };
        var request = new Option<bool>("--request") { Description = "Open a deploy request for others to approve, instead of deploying." };
        var version = new Option<string?>("--version") { Description = "Or a version of the solution (with --solution) to deploy." };
        var resolve = new Option<string[]>("--resolve")
        {
            Description = "Decide a conflict: kind/key=overwrite (the incoming item) or skip (keep this environment's), "
                          + "or one field: kind/key#/Path=theirs or ours.",
            AllowMultipleArgumentsPerToken = true,
        };
        Add(group, new Command("deploy", "Deploy what an environment, branch or version has committed into this environment.") { from, branch, version, request, resolve, SolutionOption, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await SolutionAsync(r, tenant, environment, ct);
                if (new[] { r.GetValue(from), r.GetValue(branch), r.GetValue(version) }.Count(v => v is not null) != 1)
                {
                    throw new CliException("Say where from: --from <environment>, --branch <branch> or --version <version>.");
                }
                if (r.GetValue(version) is not null && r.GetValue(request)) throw new CliException("A version deploys directly: drop --request.");
                Guid? fromId = null;
                if (r.GetValue(from) is { } name)
                {
                    var list = (await api.CallInAsync("/api/admin/environments", tenant, environment, null, null, ct))?["environments"]?.AsArray() ?? [];
                    fromId = list.FirstOrDefault(e => Api.Str(e?["name"]) == name)?["id"]?.GetValue<Guid>()
                             ?? throw new CliException($"No environment called {name}.");
                }
                if (r.GetValue(request))
                {
                    var opened = await api.CallInAsync("/api/admin/environments/deploy-requests", tenant, environment,
                        new JsonObject { ["from"] = fromId, ["branch"] = r.GetValue(branch), ["solution"] = solution?["id"]?.DeepClone() }, HttpMethod.Post, ct);
                    stdout.WriteLine($"Deploy request #{opened?["number"]}: {Api.Str(opened?["url"])}");
                    return 0;
                }
                var query = fromId is { } id ? $"from={id}"
                    : r.GetValue(version) is { } wanted ? $"version={Uri.EscapeDataString(wanted)}"
                    : $"branch={Uri.EscapeDataString(r.GetValue(branch)!)}";
                var pending = (await api.CallInAsync(Scoped($"/api/admin/environments/pending?{query}", solution), tenant, environment, null, null, ct))?.AsArray() ?? [];
                if (pending.Count == 0)
                {
                    stdout.WriteLine("Nothing to deploy.");
                    return 0;
                }
                foreach (var p in pending) stdout.WriteLine($"  {Api.Str(p?["migration"]?["name"])}");
                var (resolutions, unresolved) = Resolutions(pending, Pairs(r.GetValue(resolve)));
                if (unresolved.Count > 0)
                {
                    throw new CliException("A change conflicts with this environment; decide each (or use the console's Deployments page):\n  "
                                           + string.Join("\n  ", unresolved));
                }
                var job = await api.CallInAsync("/api/admin/environments/pending/apply", tenant, environment, new JsonObject
                {
                    ["from"] = fromId, ["branch"] = r.GetValue(branch), ["version"] = r.GetValue(version), ["upTo"] = pending[^1]?["migration"]?["migrationId"]?.DeepClone(),
                    ["solution"] = solution?["id"]?.DeepClone(), ["resolutions"] = resolutions,
                }, HttpMethod.Post, ct);
                await api.WaitJobAsync(Api.Str(job?["jobId"])!, tenant, environment, ct);
                stdout.WriteLine($"Deployed {pending.Count} commit(s).");
                return 0;
            });
    }

    /// <summary>
    /// The deployment's resolutions, keyed as the console keys them (<c>{migration}/{kind/key}</c> for
    /// the whole item, <c>…#{path}</c> for one field), from what was decided by <c>kind/key</c>; and
    /// each conflict still open, with the flags that settle it.
    /// </summary>
    internal static (JsonObject Resolutions, List<string> Unresolved) Resolutions(JsonArray pending, Dictionary<string, string> decided)
    {
        var resolutions = new JsonObject();
        var unresolved = new List<string>();
        foreach (var p in pending)
        {
            var migration = Api.Str(p?["migration"]?["migrationId"]);
            foreach (var c in p?["changes"]?.AsArray() ?? [])
            {
                if (Api.Str(c?["outcome"]) is not ("conflict" or "Conflict")) continue;
                var id = Api.Str(c?["id"])!;
                if (decided.GetValueOrDefault(id) is { } whole)
                {
                    if (whole is not ("overwrite" or "skip")) throw new CliException($"{id}: overwrite or skip, not {whole}.");
                    resolutions[$"{migration}/{id}"] = whole;
                    continue;
                }
                foreach (var conflict in c?["conflicts"]?.AsArray() ?? [])
                {
                    var path = Api.Str(conflict?["path"]) ?? "";
                    if (path.Length > 0 && decided.GetValueOrDefault($"{id}#{path}") is { } side)
                    {
                        if (side is not ("ours" or "theirs")) throw new CliException($"{id}#{path}: ours or theirs, not {side}.");
                        resolutions[$"{migration}/{id}#{path}"] = side;
                        continue;
                    }
                    unresolved.Add(path.Length == 0
                        ? $"{id} (added or deleted on both sides): --resolve {id}=overwrite or --resolve {id}=skip"
                        : $"{id} {path}: here {conflict?["ours"]?.ToJsonString()}, incoming {conflict?["theirs"]?.ToJsonString()}: "
                          + $"--resolve {id}#{path}=ours or =theirs (or the whole item: --resolve {id}=overwrite or skip)");
                }
            }
        }
        return (resolutions, unresolved);
    }
}
