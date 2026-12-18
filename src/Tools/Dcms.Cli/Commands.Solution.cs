using System.CommandLine;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Dcms.Cli;

/// <summary>
/// ADR 0045 part 2 (V7): solutions and their versions from the desktop. Committing, branches and
/// deployments stay under <c>dcms config … --solution</c>; this group holds what only solutions
/// have: making one, its versions and packages, importing, installing, starting a change. Every
/// write is a job on the server; each command waits for it and says how it ended.
/// </summary>
internal sealed partial class Commands
{
    private void AddSolutionCommands(RootCommand root)
    {
        var group = new Command("solution", "Solutions: create, versions, export and import packages, install, uninstall, start a change.");
        root.Subcommands.Add(group);
        var name = new Argument<string>("name") { Description = "The solution's unique name." };

        var display = new Option<string?>("--display-name") { Description = "Its name for people (default: the unique name)." };
        var publisher = new Option<string?>("--publisher") { Description = "Its publisher, by unique name: what it adds then starts with the publisher's prefix." };
        Add(group, new Command("create", "Make a solution: its own repository, installed in this environment.") { name, display, publisher, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                string? publisherId = null;
                if (r.GetValue(publisher) is { } wanted)
                {
                    var publishers = (await api.CallInAsync("/api/admin/publishers", tenant, environment, null, null, ct))?.AsArray() ?? [];
                    publisherId = Api.Str(publishers.FirstOrDefault(p => Api.Str(p?["uniqueName"]) == wanted)?["id"])
                                  ?? throw new CliException($"No publisher called {wanted}.");
                }
                var queued = await api.CallInAsync("/api/admin/solutions", tenant, environment, new JsonObject
                {
                    ["uniqueName"] = r.GetValue(name), ["displayName"] = r.GetValue(display), ["publisherId"] = publisherId,
                }, HttpMethod.Post, ct);
                await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine($"Created {r.GetValue(name)}. Next: dcms config clone --solution {r.GetValue(name)}");
                return 0;
            });

        Add(group, new Command("versions", "A solution's versions, newest first, with where each came from.") { name, WorkspaceOption, EnvironmentOption }, async (r, ct) =>
        {
            var (tenant, environment) = Scope(r);
            var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
            var versions = (await api.CallInAsync($"/api/admin/solutions/{Api.Str(solution["id"])}/versions", tenant, environment, null, null, ct))?.AsArray() ?? [];
            foreach (var v in versions)
            {
                var notes = Api.Str(v?["notes"])?.Split('\n')[0];
                stdout.WriteLine($"{Api.Str(v?["version"]),-12} {Api.Str(v?["source"]),-10} {Api.Str(v?["createdAt"])?[..10],-11} {notes}");
            }
            if (versions.Count == 0) stdout.WriteLine($"No versions yet. Make one: dcms solution version {r.GetValue(name)} --bump minor");
            return 0;
        });

        var number = new Argument<string?>("version") { Description = "The version, major.minor[.patch]; or say --bump.", Arity = ArgumentArity.ZeroOrOne };
        var bump = new Option<string?>("--bump") { Description = "major, minor or patch: one more than the latest version." };
        var notes = new Option<string?>("--notes") { Description = "Its release notes." };
        var from = new Option<string?>("--from") { Description = "The environment whose committed state it is (default: this one)." };
        Add(group, new Command("version", "Make a version of a solution from what an environment has committed: tagged, its package kept.") { name, number, bump, notes, from, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
                var id = Api.Str(solution["id"]);
                var version = r.GetValue(number);
                if ((version is null) == (r.GetValue(bump) is null)) throw new CliException("Name the version, or say --bump major|minor|patch.");
                if (r.GetValue(bump) is { } part)
                {
                    var latest = ((await api.CallInAsync($"/api/admin/solutions/{id}/versions", tenant, environment, null, null, ct))?.AsArray() ?? [])
                        .Select(v => Api.Str(v?["version"])).OfType<string>().Select(v => System.Version.TryParse(v, out var p) ? p : null).OfType<System.Version>()
                        .DefaultIfEmpty(new System.Version(0, 0, 0)).Max()!;
                    version = NextVersion(latest, part);
                }
                var queued = await api.CallInAsync($"/api/admin/solutions/{id}/versions", tenant, environment, new JsonObject
                {
                    ["version"] = version, ["notes"] = r.GetValue(notes), ["environment"] = await EnvironmentIdAsync(r.GetValue(from) ?? environment, tenant, environment, ct),
                }, HttpMethod.Post, ct);
                await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine($"Made {r.GetValue(name)} {version}. Export it: dcms solution export {r.GetValue(name)} {version}");
                return 0;
            });

        var exported = new Argument<string>("version") { Description = "The version to export." };
        var output = new Option<string?>("--out", "-o") { Description = "Where to write the package (default: <name>-<version>.dcms.zip)." };
        Add(group, new Command("export", "Download a version's package, to import in another workspace.") { name, exported, output, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
                var version = r.GetValue(exported)!;
                using var res = await api.RawAsync(HttpMethod.Get,
                    $"/api/admin/solutions/{Api.Str(solution["id"])}/versions/{Uri.EscapeDataString(version)}/package", tenant, environment, null, null, ct);
                await OkAsync(res, ct);
                var file = r.GetValue(output) ?? $"{r.GetValue(name)}-{version}.dcms.zip";
                await using (var target = File.Create(file)) await res.Content.CopyToAsync(target, ct);
                stdout.WriteLine($"Wrote {file}.");
                return 0;
            });

        var package = new Argument<string>("package") { Description = "A package file, or catalog:<name>@<version> from the platform's catalogue." };
        var into = new Option<string?>("--into") { Description = "The environment to import into (default: this one)." };
        var newEnvironment = new Option<string?>("--new-env") { Description = "Make this new, empty environment and import into it." };
        var variables = new Option<string[]>("--var") { Description = "A variable's value: NAME=value. Repeat for more.", AllowMultipleArgumentsPerToken = true };
        var links = new Option<string[]>("--link") { Description = "Which environment a link reference points at: reference=environment.", AllowMultipleArgumentsPerToken = true };
        var renames = new Option<string[]>("--rename") { Description = "Put an item in under a new key: kind/key=new-key.", AllowMultipleArgumentsPerToken = true };
        var decide = new Option<string[]>("--decide")
        {
            Description = "Answer what the plan asks about an item: kind/key=take (the package's), keep (what is here) or skip (leave it out).",
            AllowMultipleArgumentsPerToken = true,
        };
        var settings = new Option<string[]>("--setting")
        {
            Description = "A value for an app setting the plan names: plugins/<app>#/<setting>=value. Repeat for more.",
            AllowMultipleArgumentsPerToken = true,
        };
        var unmanaged = new Option<bool>("--unmanaged") { Description = "Let its items be edited here (default: managed, changed only by its upgrades)." };
        var removals = new Option<bool>("--confirm-removals") { Description = "Agree to remove what an upgrade drops, with any data it holds." };
        var yes = new Option<bool>("--yes", "-y") { Description = "Do it. Without it, only the plan is shown." };
        Add(group, new Command("import", "Import a package: shows its plan, then, with --yes, imports it (a job).")
            { package, into, newEnvironment, variables, links, renames, decide, settings, unmanaged, removals, yes, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                JsonObject source;
                if (r.GetValue(package)!.StartsWith("catalog:", StringComparison.Ordinal))
                {
                    var spec = r.GetValue(package)!["catalog:".Length..].Split('@', 2);
                    if (spec.Length != 2) throw new CliException("Say catalog:<name>@<version>.");
                    source = new JsonObject { ["catalogName"] = spec[0], ["catalogVersion"] = spec[1] };
                }
                else
                {
                    var path = r.GetValue(package)!;
                    if (!File.Exists(path)) throw new CliException($"No file {path}.");
                    using var form = new MultipartFormDataContent();
                    var bytes = new ByteArrayContent(await File.ReadAllBytesAsync(path, ct));
                    bytes.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                    form.Add(bytes, "file", Path.GetFileName(path));
                    using var uploaded = await api.RawAsync(HttpMethod.Post, "/api/admin/solutions/uploads", tenant, environment, form, null, ct);
                    source = new JsonObject { ["uploadId"] = (await OkAsync(uploaded, ct))?["uploadId"]?.DeepClone() };
                }
                string target;
                if (r.GetValue(newEnvironment) is { } fresh)
                {
                    if (!r.GetValue(yes)) throw new CliException($"Making environment {fresh} is a change: add --yes.");
                    var made = await api.CallInAsync("/api/admin/environments", tenant, environment, new JsonObject { ["name"] = fresh, ["empty"] = true }, HttpMethod.Post, ct);
                    target = Api.Str(made?["id"]) ?? throw new CliException($"Environment {fresh} was not made.");
                    // In a workspace in git its branch is made by a job: it opens when that is done.
                    for (var until = DateTimeOffset.UtcNow.AddMinutes(3); ; await Task.Delay(1000, ct))
                    {
                        var listed = (await api.CallInAsync("/api/admin/environments", tenant, environment, null, null, ct))?["environments"]?.AsArray() ?? [];
                        var row = listed.FirstOrDefault(e => Api.Str(e?["id"]) == target);
                        if (row?["ready"]?.GetValue<bool>() == true && Api.Str(row["headCommit"]) is not null) break;
                        if (DateTimeOffset.UtcNow > until) throw new CliException($"Environment {fresh} is still being set up; import into it when it is ready.");
                    }
                    stdout.WriteLine($"Made environment {fresh}.");
                }
                else
                {
                    target = await EnvironmentIdAsync(r.GetValue(into) ?? environment, tenant, environment, ct);
                }
                var renamed = Pairs(r.GetValue(renames));
                // plugins/<app>#/<pointer>=value, grouped by app.
                var set = new JsonObject();
                foreach (var (at, value) in Pairs(r.GetValue(settings)))
                {
                    var hash = at.IndexOf('#');
                    if (hash <= 0 || !at[(hash + 1)..].StartsWith('/')) throw new CliException($"{at}: expected plugins/<app>#/<setting>.");
                    if (set[at[..hash]] is not JsonObject app) set[at[..hash]] = app = new JsonObject();
                    app[at[(hash + 1)..]] = value;
                }
                var plan = await api.CallInAsync("/api/admin/solutions/import/plan", tenant, environment, new JsonObject
                {
                    ["source"] = source.DeepClone(), ["environment"] = target,
                    ["choices"] = new JsonObject { ["renames"] = Json(renamed), ["settings"] = set.DeepClone() },
                }, HttpMethod.Post, ct) ?? throw new CliException("No plan came back.");

                var manifest = plan["manifest"];
                stdout.WriteLine($"{Api.Str(manifest?["displayName"])} {Api.Str(manifest?["version"])}"
                                 + (Api.Str(plan["installed"]) is { } installed ? $" (upgrading from {installed})" : ""));
                var decided = Pairs(r.GetValue(decide));
                foreach (var item in plan["items"]?.AsArray() ?? [])
                {
                    var was = Api.Str(item?["renamedFrom"]) is { } old ? $" (was {old})" : "";
                    var edit = item?["localEdit"]?.GetValue<bool>() == true ? " (edited here)" : "";
                    var id = $"{Api.Str(item?["kind"])}/{Api.Str(item?["key"])}";
                    var answer = decided.GetValueOrDefault(id) is { } d ? $" -> {d}" : "";
                    stdout.WriteLine($"  {Api.Str(item?["action"]),-9} {id}{was}{edit}{answer}");
                }
                foreach (var item in plan["removed"]?.AsArray() ?? []) stdout.WriteLine($"  {"remove",-9} {Api.Str(item?["kind"])}/{Api.Str(item?["key"])}");
                if ((int?)plan["mediaFiles"] is > 0 and var media)
                {
                    stdout.WriteLine($"  {media} media file(s), {((long?)plan["mediaBytes"] ?? 0) / 1024d / 1024:0.#} MB, go into the library.");
                }

                var unresolved = new List<string>();
                foreach (var b in plan["blockers"]?.AsArray() ?? []) unresolved.Add($"{Api.Str(b?["key"])} {Api.Str(b?["detail"])}".Trim());
                // ADR 0048: each item the plan asks about is answered, or the import does not start.
                foreach (var item in plan["items"]?.AsArray() ?? [])
                {
                    if (item?["choices"]?.AsArray() is not { Count: > 0 } choices) continue;
                    var id = $"{Api.Str(item?["kind"])}/{Api.Str(item?["key"])}";
                    var options = choices.Select(c => Api.Str(c)).OfType<string>().ToList();
                    if (decided.GetValueOrDefault(id) is { } d && d != "rename" && options.Contains(d)) continue;
                    var why = Api.Str(item?["action"]) == "blocked" ? "clashes with what another solution or app holds here"
                        : item?["localEdit"]?.GetValue<bool>() == true ? "was edited here and the package changes it too"
                        : "is here already, not in any solution";
                    unresolved.Add($"{id} {why}: " + string.Join(" or ", options.Select(o => o == "rename" ? $"--rename {id}=<new-key>" : $"--decide {id}={o}")));
                }
                // Settings that do not fit this platform's plugin: a value each, unless what is here is kept.
                foreach (var item in plan["items"]?.AsArray() ?? [])
                {
                    var id = $"{Api.Str(item?["kind"])}/{Api.Str(item?["key"])}";
                    if (decided.GetValueOrDefault(id) == "keep") continue;
                    foreach (var need in item?["settings"]?.AsArray() ?? [])
                    {
                        unresolved.Add($"{id} setting {Api.Str(need?["pointer"])} {Api.Str(need?["message"])}: --setting {id}#{Api.Str(need?["pointer"])}=<value>");
                    }
                }
                foreach (var w in plan["warnings"]?.AsArray() ?? []) stdout.WriteLine($"  warning   {Api.Str(w?["key"])} {Api.Str(w?["detail"])}".TrimEnd());
                var given = Pairs(r.GetValue(variables));
                var values = new JsonObject();
                foreach (var v in plan["variables"]?.AsArray() ?? [])
                {
                    var key = Api.Str(v?["name"])!;
                    var value = given.GetValueOrDefault(key) ?? (v?["secret"]?.GetValue<bool>() == true ? null : Api.Str(v?["default"]));
                    if (value is null) unresolved.Add($"{key} needs a value: --var {key}=...{(Api.Str(v?["description"]) is { } d ? $"  ({d})" : "")}");
                    else
                    {
                        values[key] = value;
                        // Said, not taken silently: a default is the solution makers' guess, not this environment's value.
                        stdout.WriteLine(given.ContainsKey(key)
                            ? $"  var       {key} = {(v?["secret"]?.GetValue<bool>() == true ? "(secret)" : value)}"
                            : $"  var       {key} = {value}  (its default; --var {key}=... to set another)");
                    }
                }
                var givenLinks = Pairs(r.GetValue(links));
                var linkValues = new JsonObject();
                foreach (var l in plan["linkReferences"]?.AsArray() ?? [])
                {
                    if (Api.Str(l) is not { } key) continue;
                    if (givenLinks.GetValueOrDefault(key) is { } env) linkValues[key] = await EnvironmentIdAsync(env, tenant, environment, ct);
                    else unresolved.Add($"link {key} needs an environment: --link {key}=<environment>");
                }
                if ((plan["removed"]?.AsArray().Count ?? 0) > 0 && !r.GetValue(removals)) unresolved.Add("this upgrade removes items: --confirm-removals");
                if (unresolved.Count > 0)
                {
                    foreach (var u in unresolved) stderr.WriteLine($"! {u}");
                    return 1;
                }
                if (!r.GetValue(yes))
                {
                    stdout.WriteLine("Nothing left to decide. Run again with --yes to import.");
                    return 0;
                }
                var queued = await api.CallInAsync("/api/admin/solutions/import", tenant, environment, new JsonObject
                {
                    ["source"] = source.DeepClone(), ["environment"] = target, ["choices"] = new JsonObject
                    {
                        ["managed"] = !r.GetValue(unmanaged), ["variables"] = values, ["linkReferences"] = linkValues,
                        ["confirmRemovals"] = r.GetValue(removals), ["renames"] = Json(renamed), ["decisions"] = Json(decided), ["settings"] = set.DeepClone(),
                    },
                }, HttpMethod.Post, ct);
                await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine($"Imported {Api.Str(manifest?["uniqueName"])} {Api.Str(manifest?["version"])}.");
                return 0;
            });

        var where = new Option<string?>("--env-name") { Description = "The environment (default: this one)." };
        Add(group, new Command("install", "Install a solution in an environment, empty: deploy into it from another environment next.") { name, where, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
                var queued = await api.CallInAsync($"/api/admin/solutions/{Api.Str(solution["id"])}/install", tenant, environment,
                    new JsonObject { ["environment"] = await EnvironmentIdAsync(r.GetValue(where) ?? environment, tenant, environment, ct) }, HttpMethod.Post, ct);
                await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine($"Installed {r.GetValue(name)}.");
                return 0;
            });

        Add(group, new Command("uninstall", "Take a solution out of an environment, with everything it holds there.") { name, where, yes, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
                var id = Api.Str(solution["id"]);
                var target = await EnvironmentIdAsync(r.GetValue(where) ?? environment, tenant, environment, ct);
                var plan = await api.CallInAsync($"/api/admin/solutions/{id}/uninstall?environment={target}", tenant, environment, null, null, ct);
                foreach (var b in plan?["blockers"]?.AsArray() ?? []) stderr.WriteLine($"! {Api.Str(b?["key"])} {Api.Str(b?["detail"])}");
                if ((plan?["blockers"]?.AsArray().Count ?? 0) > 0) return 1;
                foreach (var item in plan?["removed"]?.AsArray() ?? []) stdout.WriteLine($"  remove    {Api.Str(item?["kind"])}/{Api.Str(item?["key"])}");
                if (!r.GetValue(yes))
                {
                    stdout.WriteLine("Run again with --yes to remove these. Apps are switched off instead, their data kept: they stay as this environment's own until deleted.");
                    return 0;
                }
                var queued = await api.CallInAsync($"/api/admin/solutions/{id}/uninstall", tenant, environment,
                    new JsonObject { ["environment"] = target, ["confirmRemovals"] = true }, HttpMethod.Post, ct);
                await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine($"Uninstalled {r.GetValue(name)}.");
                return 0;
            });

        var branch = new Argument<string>("branch") { Description = "The new branch, e.g. feature/payroll." };
        var noPreview = new Option<bool>("--no-preview") { Description = "No preview environment for it." };
        Add(group, new Command("start", "Start a change: a branch at what an environment holds, previewed in an environment of its own.") { name, branch, from, noPreview, WorkspaceOption, EnvironmentOption },
            async (r, ct) =>
            {
                var (tenant, environment) = Scope(r);
                var solution = await NamedSolutionAsync(r.GetValue(name)!, tenant, environment, ct);
                var queued = await api.CallInAsync($"/api/admin/solutions/{Api.Str(solution["id"])}/changes", tenant, environment, new JsonObject
                {
                    ["environment"] = await EnvironmentIdAsync(r.GetValue(from) ?? environment, tenant, environment, ct),
                    ["branch"] = r.GetValue(branch), ["preview"] = !r.GetValue(noPreview),
                }, HttpMethod.Post, ct);
                var job = await WaitAsync(queued, tenant, environment, ct);
                stdout.WriteLine(Api.Str(job?["result"]?["preview"]) is { } preview
                    ? $"Branch {r.GetValue(branch)} is ready; each push to it shows in environment {preview}."
                    : $"Branch {r.GetValue(branch)} is ready.");
                return 0;
            });
    }

    /// <summary>One more than <paramref name="latest"/> in <paramref name="part"/>, the parts after it reset.</summary>
    internal static string NextVersion(System.Version latest, string part) => part switch
    {
        "major" => $"{latest.Major + 1}.0.0",
        "minor" => $"{latest.Major}.{latest.Minor + 1}.0",
        "patch" => $"{latest.Major}.{latest.Minor}.{Math.Max(latest.Build, 0) + 1}",
        _ => throw new CliException("--bump is major, minor or patch."),
    };

    private async Task<JsonNode> NamedSolutionAsync(string name, string tenant, string? environment, CancellationToken ct) =>
        ((await api.CallInAsync("/api/admin/solutions", tenant, environment, null, null, ct))?["solutions"]?.AsArray() ?? [])
        .FirstOrDefault(s => Api.Str(s?["uniqueName"]) == name) ?? throw new CliException($"No solution called {name}. See: dcms config solutions");

    /// <summary>An environment's id by its name; production when none is named.</summary>
    private async Task<string> EnvironmentIdAsync(string? name, string tenant, string? environment, CancellationToken ct)
    {
        var list = (await api.CallInAsync("/api/admin/environments", tenant, environment, null, null, ct))?["environments"]?.AsArray() ?? [];
        var found = name is null ? list.FirstOrDefault(e => e?["isProduction"]?.GetValue<bool>() == true) : list.FirstOrDefault(e => Api.Str(e?["name"]) == name);
        return Api.Str(found?["id"]) ?? throw new CliException($"No environment called {name ?? "production"}.");
    }

    /// <summary>The job a write queued, followed to its end; an answer with no job (done at once) is returned as it is.</summary>
    private async Task<JsonNode?> WaitAsync(JsonNode? answer, string tenant, string? environment, CancellationToken ct) =>
        Api.Str(answer?["jobId"]) is { } jobId ? await api.WaitJobAsync(jobId, tenant, environment, ct) : answer;

    private static async Task<JsonNode?> OkAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode)
        {
            return res.Content.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) : null;
        }
        var text = await res.Content.ReadAsStringAsync(ct);
        throw new CliException($"Refused ({(int)res.StatusCode}): {(text.Length > 400 ? text[..400] : text)}");
    }

    private static JsonObject Json(Dictionary<string, string> pairs) => new(pairs.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
}
