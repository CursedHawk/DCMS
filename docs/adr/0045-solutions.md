# ADR 0045: Solutions — portable, versioned sets of configuration

**Status:** accepted (2026-12-09); S0–S6 built 2026-12-10, part 2 (the Solutions hub, version
management, jobs for every git write) in progress · supersedes ADR 0044's "one configuration
repository per workspace" and ADR 0028's single per-workspace pipeline

## Context

ADR 0044 made git the source of truth for configuration, with **one** repository per workspace
(`tenant-{slug}/configuration`) and one branch per environment. That moves configuration between
environments of one workspace, along one pipeline. It cannot:
- move a coherent set of items to another workspace, or into a new one;
- give independent parts of a workspace their own stage lines. A shared-data service with
  development and production cannot sit next to a website with development, test and production,
  because `Service` environments are outside the pipeline;
- check dependencies or clashes when configuration arrives.

The model to follow is Power Platform's **solutions**: named, versioned containers of components
that are packaged, imported, upgraded and removed, with pipelines per solution.

The user's decisions (2026-12-09):
- **One repository per solution.** Its branches are the environments in that solution's pipeline,
  and its tags are versions. Code repositories stay one per site or Functions app.
- **Exactly one owning solution per item**, or none, in which case the item is local and not in
  git. There is no layer stack.
- **Publisher prefix** for new items. An import's clashes go through a wizard that fixes what the
  user can fix. When it cannot, the wizard offers to import into a new environment.
- **Commits are made in the console**, on a source-control screen per solution.
- **Site and Functions code is locked to its environment.** It moves only through a deployment or
  copy that includes it, keeping its git history. Nobody in one environment changes another
  environment's code.

## Decision

### The model

| Power Platform | DCMS |
|---|---|
| publisher + prefix | `tenancy.publishers`. The stable id travels in packages. |
| solution | `tenancy.solutions`. Repository `tenant-{slug}/{uniqueName}`, manifest `.dcms/solution.json`, item files as in ADR 0044. |
| solution installed in an environment | `tenancy.solution_environments`. Holds what used to be on the environment: branch, head, fork, approvals, auto-deploy, `PromotesFrom`. Also holds the version and managed state. |
| solution component | `tenancy.solution_components`, with `(environment, kind, key)` unique. |
| default solution / preferred solution | The conversion puts every item in `main`. Each environment names a preferred solution for new items. |
| environment variable definition | Declared in the manifest. Values are per (environment, solution). |
| connection reference | **Link references:** a solution declares that it needs a link, and each environment binds that need to a target environment. |
| managed solution | The item lock by solution (`EnvironmentPolicy` Managed). Changed only by an upgrade. |
| pipeline | Per solution, over any environments. |
| solution `.zip`, Package Deployer | A `.dcms` package containing the manifest, the tree, the solution repository's history as a git bundle, and bundles of every pointed code repository. A bundle keeps commit ids, so code pointers stay valid. |
| AppSource / Dynamics 365 apps | A platform catalogue of solutions, and creating a workspace from a solution. |

### Deliberate deviations from Power Platform
- **No layers.** One owner per item. Something shared goes into a base solution that others depend on.
- **A deployment is a merge of source**, reviewed per item (ADR 0044), not the import of a built artifact.
- **Links share resources between environments.** Power Platform has nothing native for this.
- **Variables keep the `${{ vars.X }}` / `${{ secrets.X }}` syntax.**

### Imports
A dry run classifies every item and problem, and a wizard resolves them:
- **Prerequisites:** a missing plugin is enabled; an unknown plugin or a missing contract major
  blocks the import.
- **Required solutions:** installed from the same upload or from the catalogue.
- **Clashes on `(kind, key)`:**
  - the same solution id is an upgrade;
  - a local item is taken over, with the difference shown;
  - an item owned by another solution is renamed if every reference to it is configuration,
    with those references rewritten;
  - an instance slug, which is a public address that code refers to, blocks the import.
- **Values and bindings:** values for declared variables and secrets; link references bound to
  environments that host the required solution.
- **Limits:** tenant limits are checked.

Anything still blocked offers one way out: **import into a new environment**.

An upgrade lists removed items with their data consequences and needs explicit consent. An
uninstall is refused while another installed solution depends on the one being removed.

### Code stays in its environment
Every branch of a code repository belongs to one environment by its name:
- **production:** `release`, `main` and unprefixed names;
- **any other environment:** `env/{name}` and `{name}/…`.

The IDE and git routes list and write only the current environment's branches; the others are
read-only. Forgejo protection per namespace covers pushes from outside. A deployment merges the
pointed commit into the target's live branch, so history moves with the code.

**Code is compared by what it holds.** An environment whose branch had moved on gets a deployment's
code as a new commit with the same files, so the same code can sit under two commit ids. A review
(pending, apply, rollback) and an import plan compare a code-pointing property (sites' `Release`,
Functions' `Live`) by the commit's git tree, found by the kind's `ContentOfAsync` in the
repositories a deployment takes code from. Same tree means same value: it is never a change and
never a conflict. A commit no repository has falls back to comparing ids. The values stored and
written are still commit ids.

## Consequences

- Each solution moves and versions on its own. A workspace has as many pipelines as it has solutions.
- `Purpose = Service` becomes a label only.
- Every kind gains `References()`. That also completes ADR 0044's promised reference check on
  outside pushes.
- Existing workspaces are converted by a job, with the same pattern as `environments.git-convert`:
  `configuration` becomes solution `main`, which owns every item it holds.
- Existing bare slugs stay as they are; only new items in a prefixed solution are prefixed.

## Deviations from the plan

Recorded as the phases were built; each is explained under *As built*.
- **No conversion job and no feature flag (S1).** `main` has no row: it is the configuration
  repository and the environments' own columns.
- **An install starts from its own root commit (S1)**, holding the manifest alone, not from the
  solution's first commit.
- **Items are claimed when changes are read (S1)**, not stamped by every create endpoint. Changing
  the preferred solution pins earlier items to main.
- **No separate source-control screen (S2).** The Deployments page takes `?solution=`. The CLI is
  `dcms config … --solution`, not a `dcms solution` group.
- **Versions (tags) arrive with packages (S4)**, not S2. **Previews stay main's.**
- **A solution's deployment needs at least the environment's own approvals (S2)**, and its pipeline
  is managed from production. Both were added after a security review.
- **Variable values stay per environment (S3)**, one namespace shared by its solutions. The
  manifest declares which variables a solution uses; values are not per (environment, solution).
  Publisher prefixes (S5) keep the names apart.
- **A link reference does not name the solution it needs (S3)**, and binding one does not check
  that the target holds it. The reference binds to any environment of the workspace.
- **Packages are made and read on the request (S4)**, with no export job and no MinIO. The import
  sends the file twice: once for the plan, once with the choices. It is never stored.
- **The import review is one dialog (S4)**, not a multi-page wizard. It has no "new environment"
  button: when something blocks the import, it says to make an empty environment and pick it.
- **No renaming on a clash (S4).** An item another solution owns blocks the import. Limits beyond
  the environment count are not checked before the import; the kinds enforce them as they apply.
- **An environment gated by approvals refuses imports (S4).** Import before the gate, then deploy
  through it.
- **Uninstall works for any solution (S4)**, not only managed ones. Removing items is reviewed and
  must be agreed to.
- **The CLI has no `dcms solution` group.** It uses the ops: `dcms op call solutions.package
  --out …` and `solutions.import-plan` / `solutions.import` with `-f file=…`.
- **The prefix is enforced when a solution's changes are committed (S5)**, not by each create
  endpoint. Only additions must carry it. A push straight to a solution's repository is not checked.
  `SlugField` (plugin and connection slugs) shows the prefix and offers to add it.
- **Code is taken only from the item's own `code/{kind}/{key}` branch (S4, security review).** Its
  tip must be exactly the commit named. An import or uninstall also needs `environments:promote`
  in the environment it deploys into.
- **The catalogue is object storage, not a table (S6).** It lives under `solution-catalog/` in
  the sites bucket: a zip and its manifest per version. Workspaces see it on the Solutions tab
  (Deployments), not under Marketplace. The console uploads a package through platform-api's
  proxy, which buffers the body, so a catalogue package is limited by that service's request size.
- **A new workspace's solutions are installed by its git conversion job (S6)**, managed, into
  production, once its configuration is in git.
- **Link references live on the environment row** (`LinkReferencesJson`), not in a table of their
  own. Links keep their target's id, so the runtime (`ContractLinks`, `EnvironmentLinkRouting`)
  is unchanged. Existing links needed no conversion: an unbound name means the environment of
  that name.

## As built

**S1 (model).** The workspace's `main` solution has no row: its id is the tenant's, its repository
is the configuration repository, and its branch, head and pipeline stay on `tenancy.environments`.
So no conversion job and no feature flag were needed: a workspace without solutions works exactly
as before. Any other solution has a `solutions` row, a `solution_environments` row per environment
it is installed in, and `solution_components` for what it owns there; an item without a component
is main's.

The deployment engine takes a solution's *view* of an environment (`TenantEnvironment.ForSolution`)
wherever it takes an environment. A view reads and writes the solution's repository, branch, head,
baseline and log (`SolutionId` on baselines and log rows), and exports only the items it owns.
- A solution's deployment may take over an item main holds in the target (it is reviewed against
  main's value). Changes to items another solution owns there are skipped, as `Local`.
- Items made while a solution is *preferred* are claimed by it when changes are next read. Changing
  the preferred solution first settles what was made before: it goes to the old preferred solution
  or is pinned to main (a component row naming the tenant).
- Moving an item is a commit in both repositories, of its last committed value.
- Installing a solution starts its branch there from the manifest alone (`.dcms/solution.json`,
  carried by every commit). A new environment copies every solution its source holds.
- Pushes to a solution's repository are checked, without the reference check, until S3 declares
  cross-solution requirements. Pushes are never auto-deployed until S2's per-solution pipelines.

**S2 (source control and pipelines).** There is no separate source-control screen. The Deployments
page takes `?solution=` and works on that solution: its uncommitted changes, commits, history,
incoming deployments, rollbacks and deploy requests. A *Solutions* tab lists the solutions, installs
one here, sets the preferred one, moves items between solutions, and edits a solution's pipeline
here. Every deployment route and job takes an optional `solution`, and pushes to a solution's
repository auto-deploy along that solution's pipeline. `dcms config … --solution <name>` and
`dcms config solutions` do the same from the desktop. Versions (tags) come with packages (S4).
Previews stay main's. `Purpose = Service` already only labels an environment: nothing in the
engine treats it differently.

**S3 (dependencies, variables, link references).** Every commit of a solution rewrites its
manifest from what it commits:
- `requires.plugins`: the plugins of the apps it holds;
- `requires.items`: every required reference it does not hold, with the solution holding each
  (none: the workspace's main), and `requires.solutions` for those solutions;
- `variables`: each `${{ vars.X }}` / `${{ secrets.X }}` its items use;
- `links`: the link references its links name.

A push to any configuration repository is checked for missing references, except those its
manifest declares. Links are keyed `{kind}/{reference}/{key}`. Each environment binds references
on its Links tab (`/environments/{id}/link-references`, managed from production).

**S4 (packages).** A package (`{name}-{version}.dcms.zip`) holds:
- `solution.json`: the manifest, with its version and the code commits;
- `config.bundle`: the solution's history up to the exported commit, which is tagged `v{version}`
  and must be higher than every earlier tag;
- `code/{n}.bundle`: the commit each site (`Release`) and Functions app (`Live`) runs.

A solution keeps one id across workspaces: an imported one has its own row with `OriginId`, and
its manifests carry `PackageId`. `SolutionPackages` plans an import into an environment:
- **items:** add, update, take over from main, or blocked when another solution owns them;
- **removed:** what an upgrade drops;
- **blockers:** an unknown plugin, a required solution or item missing, a version not higher, an
  environment gated by approvals;
- **needs:** values for variables, and environments for link references.

The import pushes the code to `code/{kind}/{key}` branches of the solution's repository, which
sites and Functions apps now also search for a commit. It tags the history and commits the
configuration as one change on `package/{version}`, on top of what the environment holds. Then the
ordinary apply job deploys that branch; only the server may set `EnvironmentApplyPayload.Package`.
After the apply, `FinishAsync` records the version and, for a managed import, locks the items.
Uninstall deploys a commit holding only `.dcms/` and then removes the solution's rows from the
environment. It is refused while another solution there points at its items.

**S5 (publishers).** A workspace has publishers (`/publishers`), each with a 2–8 character
prefix. Setting a solution's publisher (`/solutions/{id}/publisher`) makes every item its commits
add start with `{prefix}-`. That applies to plugin slugs, role names, API connection slugs and
user-auth role keys (`SolutionPrefix`); otherwise the commit is refused with the name to use. The
manifest carries the publisher, and an import makes it in the target workspace by name.

**S6 (catalogue).** `SolutionCatalog` keeps published packages (`{name}/{version}.zip` and
`.json`). Console routes publish, list and withdraw them: `/api/admin/platform/solutions`, behind
platform-api's `/api/platform/solutions`, needing `platform:tenants:write` (read to list). The
proxy now keeps the caller's content type. A workspace lists the catalogue with the version
installed in the current environment (`/solutions/catalog`). It plans and imports a version as it
would a file (`/solutions/catalog/plan`, `/import`), so an upgrade is the same review. The console's
Create workspace takes catalogue solutions (`CreateRequest.Solutions`), which ride on
`EnvironmentGitConvertPayload.Solutions`.

The implementation plan, phases S0–S6, is tracked on the kanban epic.

## Part 2: the Solutions hub (as built)

Phases S0–S6 were built, but nobody could find them: they lived on a tab of a Deployments page
with no menu entry. Part 2 (kanban epic "Solutions hub + version management") makes versions a
place of their own and moves every git write into a job.

**V0, foundations.**
- Commit, withdraw, solution create/install/move/delete, versions, imports and uninstalls are jobs
  in jobs-worker under the environment lock. Routes check what they can first (nothing to commit,
  a taken name, uninstall blockers) and answer `202 {jobId}`; the console follows the job.
- Repositories are mirrored per process (`Forgejo:MirrorDir`) and fetched instead of cloned.
- Bucket `dcms-solutions`: version packages, a day's import uploads, the platform catalogue.
- `tenancy.solution_versions`: a version's package is stored before its tag is pushed.

**V1–V2, the hub.** `/solutions` (sidebar, command palette) lists every solution, Main included,
with its version or head in each environment. `/solutions/{id|main}` has tabs: overview, changes,
history (a commit opens what it changed), versions (create with a suggested number and notes,
download, compare, deploy one into the environment on the page), branches and deploy requests,
deploy (from pipeline environments, a branch, or a version), pipeline (every stage editable),
items (search, filter, bulk move), settings (rename, publisher, preferred, install or uninstall
per environment, delete). `/deployments` redirects to Main's page. A version is a deployment
source like a branch: its tag, every commit re-checked.

### Deviations in part 2

- **Import is one job with stages, not a Group with child jobs.** Its apply step calls the apply
  job's code inline, so it is one ledger row with stage progress.
- **No compose volume for the mirror directory.** A restarted container clones once again.
- **Versions list `solution_versions` rows only.** Tags pushed by S4 before the table existed are not
  listed; they still deploy by number.
- **No `GET /solutions/overview`.** The list reads `GET /solutions`, which already carries each
  install's head and version; it does not show pending counts per environment.
- **History is the deployment log with a commit view**, not a separate branch log, and diffs are the
  console's field-by-field view rather than Monaco's.
- **No separate "Claim" action.** Moving an item out of Main is the items tab of Main.
- **The environment picker switches the whole console** to that environment (the top bar's switch);
  the page shows that environment's view.
- **Solution variables (`.dcms/variables.json`) wait for the import wizard (V4).**

**V4, the import wizard.** A side sheet in five steps: the package (a file, or a catalogue version;
the catalogue's Install and Upgrade open it pre-filled), where it goes (an environment, or a new
empty one made on the spot), a review (what it adds, updates, takes over and removes, each change
opened field by field; clashes; blockers with their way out), the values it needs (with its makers'
descriptions and defaults), and a last look (managed, removals agreed). Then the import job, its
progress, and a link to the solution.

- **Renaming a clash.** An item another solution owns here can go in under a new key (the
  publisher's prefix is suggested), when its kind keeps identity across a rename (roles, today)
  and nothing in the package points at it. The plan is read again with the renames; the import
  rewrites the package's files before it commits them.
- **A required solution from the catalogue** is installed from the review step in one click when
  it asks for nothing; otherwise the wizard says to import it first.
- **Variable descriptions and defaults** are kept on the solution (`solutions.VariablesJson`,
  edited in its Settings) and stamped into the manifest on every commit and every package. A
  secret never has a default.

Deviations in V4:
- The descriptions live on the solution row, not in a `.dcms/variables.json` file in its
  repository: no git write for an edit, and a package always carries the latest.
- Renames cover kinds that support them (roles); a clash of any other kind still points to a new
  environment.
- The wizard's state is the sheet's, not the URL's.
- No storage estimate among the checks; the environment count is enforced where the new
  environment is made.

**V5, packages and the catalogue.** A version's file is built once, by the version job, and every
download, import and catalogue publish uses that file. The manifest now carries the version's
release notes and each bundle's SHA-256; opening a package checks every bundle it vouches for and
refuses one changed on the way (`packageChanged`). A package made before checksums is read as it is.
The console publishes a version a workspace keeps straight from where it is kept
(`solutions.catalog-publish`, a platform job): pick the workspace, then the version, with its notes
shown. The catalogue shows each version's notes, in the console and in the workspace's Solutions
list, where "Upgrade" now means a higher version, not a different one. Imported and catalogue
installs keep the package's notes on their version row.

Deviations in V5:
- Uploading a file to the catalogue from the console stays a request, not a job: it is one checked
  copy, and the ~30 MB proxy limit still applies (noted at the delegation).
- The workspace's catalogue view is a section of the Solutions list, not a separate tab.

**V3, a solution's own changes and previews.** A solution has its own preview branch patterns
(`solutions.PreviewBranches`, edited on its Pipeline tab; main's stay the workspace's). A push to a
matching branch of the solution's repository, or **Start a change** on its Branches tab (the
`solutions.start-change` job: the branch at an environment's head, a preview forked from there if
asked), makes a feature environment named for `{solution}/{branch}`. In it only that solution follows
the branch, deployed whole push by push; main and every other solution there follow nothing. The
Branches tab shows **Open preview** on a previewed branch. The preview goes when the branch is
deleted, or once a deployment has taken the branch whole into another environment (merged), and
the branches the preview kept in each repository go with it. Main's previews now prune theirs too.

Deviations in V3:
- A preview is removed by a merge only when the branch is deployed whole (nothing left pending
  from it); Forgejo's own merge of a deploy request is not watched.
- Previews of main and of solutions are named and found by environment name (`pv-…`), no longer by
  their main branch; the two agree for every preview made before.

**V6, validation and checks.** A config kind may say what it would refuse in a value
(`IEnvironmentConfigKind.Validate`, a default member of the SDK); a push's check runs it, so a
commit that cannot apply is never green. API connections use it with the rules their screen and
apply already hold. A commit pushed from outside the platform must give what it adds the
publisher's prefix: checked when a deployment takes it (a branch, a version, a preview), against
its own parent, never against older items, and not for a package's commits, which were made
under their own workspace's rules. `POST /api/admin/config/check` checks a working tree as a push
would be checked and lists what it changes against the environment's branch, item by item; the CLI
gives it as `dcms config validate` and `dcms config diff`, scoped with `--solution`.

Deviations in V6:
- No `RequireGreenChecks` switch: every deployment from a branch, version or deploy request
  already checks each commit it could apply again (RefSourceAsync), whatever any status says. A
  switch would add nothing.
- No dry-run review of auto-deploy targets in the push check; the push job's result already lists
  each target's outcome (deployed, request opened, refused and why).
- The prefix on pushed commits is enforced when a deployment takes them, not in the push's
  status: the status checks the content, and the deployment says which key needs the prefix.
- Roles get no name check of their permissions: the roles API accepts any permission name, so git
  must not refuse what the console allows.

**V7, `dcms solution`.** `create`, `versions`, `version` (a number or `--bump major|minor|patch`,
`--notes`, `--from <environment>`), `export` (a version's package to a file), `import` (a file or
`catalog:<name>@<version>`, `--into` or `--new-env`, `--var`, `--link`, `--rename`, `--unmanaged`,
`--confirm-removals`), `install`, `uninstall` and `start` (a change, previewed unless
`--no-preview`). Every write waits for its job and says how it ended. `import` shows the plan and
names each thing left to decide with the flag that decides it; only `--yes` imports.

Deviations in V7:
- Not interactive: what the plan leaves open is named, with its flag, and the command stops, so an
  agent and a person run it the same way.
- `status`, `diff`, `commit`, `branches`, `deploy`, `requests` and `clone` stay where they were,
  under `dcms config … --solution`; this group does not repeat them.

**V8, code and content.** A site's key is unique in its environment (a unique index on tenant,
environment and key); a key found twice when the index arrived is kept by the oldest site, and each
other gets the key with a suffix of its own id, going on as a site of its own.

Deviations in V8:
- The `SitesConfigKind` fallbacks stay. Laying a deployment's commits onto an environment whose
  code moved on (`ApplyRange`), copying a tree from another repository (`PutTree`), and giving a
  site that arrives its editor's branch (`Transplant`) are still the only ways when a shared
  repository cannot fast-forward (a hotfix in one environment), and for a package's code.
- Deferred to their own item: build reuse by tree (it must first be shown that a build's output
  holds nothing of its environment, such as addresses), and `@media` references with media in
  packages. Within a workspace media ids already carry over unchanged, as the library is the
  workspace's; only content packaged into another workspace needs them.

### Follow-up (#770): build reuse by content, media in packages

- **A build is reused for the same files under any commit.** Each site build records
  `ContentHash`, SHA-256 over its snapshot's files (paths in ordinal order, `path\0content\0`),
  and `ReusedFromBuildId` when its artifacts were copied rather than built. The proof the plan
  asked for: a git-backed build (Vite, static files) runs in the fixed sandbox image with a
  scrubbed environment (PATH, CI, npm settings, HOME, the optional registry), so its output is a
  function of its files alone; nothing of the environment (addresses, keys) goes in. Runtime
  configuration reaches a site at request time, never through its build. Builds made before the
  column are still found by commit and repository.
- **Content names media by hash, `@media:{sha256}`.** A media field holding an asset id becomes
  the marker, and so does the id in a `/api/media/{id}/…` address inside text. Applying resolves
  the hash to the workspace's file of that hash (the oldest, where several are); one the library
  lacks fails the apply and names the file. Within a workspace that is the same asset as before.
- **A package carries the files its content names**, as `media/{sha256}` entries listed in the
  manifest's `media` and its checksums (the original, or the largest copy kept when originals were
  deleted). The plan counts what the target's library lacks (`mediaFiles`, `mediaBytes`), blocks
  when a named file is in neither, or does not fit the storage quota; the import adds them through
  the ordinary ingest (its checks, sanitising and quota) before the configuration is applied.
- `MediaAsset.OriginSha256` keeps the hash a file is also known by: the one content named it by
  when it came in a package, or what it hashed to before the worker's sanitising pass rewrote
  `Sha256`. Both are indexed and both resolve.

### S6 follow-up (2026-12-22)

- **A new workspace's starter solutions take their makers' variable defaults**: nobody is there to
  answer. One that needs more (a value without a default, a link, a decision) fails the job naming
  it, after the others are installed; it is then installed from the catalogue by hand.
