using System.CommandLine;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Dcms.Cli;

/// <summary>
/// ADR 0044 GC4.6: the workspace's configuration from the desktop. The configuration repository is
/// plain git (clone it, branch, push); these commands are the server's half: what an environment
/// has not committed yet, committing it, and deploying a branch or environment into another.
/// </summary>
internal sealed partial class Commands
{
    private void AddConfigCommands(RootCommand root)
    {
        var group = new Command("config", "The workspace's configuration in git: clone, status, commit, branches, deploy.");
        root.Subcommands.Add(group);

        var into = new Argument<string?>("directory") { Description = "Where to clone it (default: <workspace>-configuration).", Arity = ArgumentArity.ZeroOrOne };
        var ssh = new Option<bool>("--ssh") { Description = "Clone over SSH, with your own key." };
        Add(group, new Command("clone", "Clone the workspace's configuration repository.") { into, ssh, WorkspaceOption }, async (r, ct) =>
        {
            var (tenant, _) = Scope(r);
            var plan = await api.CallInAsync("/api/admin/environments/git/convert", tenant, null, null, null, ct);
            var url = Api.Str(plan?[r.GetValue(ssh) ? "sshUrl" : "cloneUrl"])
                      ?? throw new CliException("This workspace's configuration is not in git yet.");
            var dir = r.GetValue(into) ?? $"{tenant}-configuration";
            using var git = Process.Start(new ProcessStartInfo("git", ["clone", url, dir]) { UseShellExecute = false })!;
            await git.WaitForExitAsync(ct);
            if (git.ExitCode == 0) stdout.WriteLine($"Cloned into {dir}. Environment branches take only the platform's pushes: work on a branch of your own.");
            return git.ExitCode;
        });

        Add(group, new Command("status", "What this environment changed and has not committed.") { WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var changes = (await api.CallInAsync("/api/admin/environments/changes", tenant, environment, null, null, ct))?.AsArray() ?? [];
            foreach (var c in changes) stdout.WriteLine($"{Api.Str(c?["op"]) ?? "change",-8} {Api.Str(c?["kind"]),-18} {Api.Str(c?["key"])}");
            stdout.WriteLine(changes.Count == 0 ? "Nothing to commit." : $"{changes.Count} uncommitted. Next: dcms config commit -m \"...\"");
            return 0;
        });

        var message = new Option<string>("--message", "-m") { Description = "What the commit does.", Required = true };
        Add(group, new Command("commit", "Commit what this environment changed, onto its branch.") { message, WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var result = await api.CallInAsync("/api/admin/environments/migrations", tenant, environment,
                new JsonObject { ["name"] = r.GetValue(message) }, HttpMethod.Post, ct);
            stdout.WriteLine(Api.Str(result?["commit"]) is { } sha ? $"Committed {sha[..Math.Min(12, sha.Length)]}." : "Committed.");
            return 0;
        });

        Add(group, new Command("branches", "The configuration branches, each's check, and which this environment takes from.") { WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            foreach (var b in (await api.CallInAsync("/api/admin/environments/branches", tenant, environment, null, null, ct))?.AsArray() ?? [])
            {
                var mark = b?["deploysHere"]?.GetValue<bool>() == true ? (b["autoDeploys"]?.GetValue<bool>() == true ? "auto" : "takes") : "";
                stdout.WriteLine($"{Api.Str(b?["name"]),-32} {Api.Str(b?["head"])?[..Math.Min(12, Api.Str(b?["head"])?.Length ?? 0)],-12} {Api.Str(b?["check"]) ?? "-",-8} {Api.Str(b?["environment"]) ?? "",-16} {mark}");
            }
            return 0;
        });

        var from = new Option<string?>("--from") { Description = "The environment to deploy from (its name)." };
        var branch = new Option<string?>("--branch") { Description = "Or a configuration branch to deploy from." };
        var request = new Option<bool>("--request") { Description = "Open a deploy request for others to approve, instead of deploying." };
        Add(group, new Command("deploy", "Deploy what an environment or branch has committed into this environment.") { from, branch, request, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                if ((r.GetValue(from) is null) == (r.GetValue(branch) is null)) throw new CliException("Say where from: --from <environment> or --branch <branch>.");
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
                        new JsonObject { ["from"] = fromId, ["branch"] = r.GetValue(branch) }, HttpMethod.Post, ct);
                    stdout.WriteLine($"Deploy request #{opened?["number"]}: {Api.Str(opened?["url"])}");
                    return 0;
                }
                var query = fromId is { } id ? $"from={id}" : $"branch={Uri.EscapeDataString(r.GetValue(branch)!)}";
                var pending = (await api.CallInAsync($"/api/admin/environments/pending?{query}", tenant, environment, null, null, ct))?.AsArray() ?? [];
                if (pending.Count == 0)
                {
                    stdout.WriteLine("Nothing to deploy.");
                    return 0;
                }
                foreach (var p in pending) stdout.WriteLine($"  {Api.Str(p?["migration"]?["name"])}");
                if (pending.Any(p => p?["changes"]?.AsArray().Any(c => Api.Str(c?["outcome"]) is "conflict" or "Conflict") == true))
                {
                    throw new CliException("A change conflicts with this environment: decide it in the console's Deployments page.");
                }
                var job = await api.CallInAsync("/api/admin/environments/pending/apply", tenant, environment, new JsonObject
                {
                    ["from"] = fromId, ["branch"] = r.GetValue(branch), ["upTo"] = pending[^1]?["migration"]?["migrationId"]?.DeepClone(),
                }, HttpMethod.Post, ct);
                stdout.WriteLine($"Deploying {pending.Count} commit(s): job {Api.Str(job?["jobId"])}.");
                return 0;
            });
    }
}
