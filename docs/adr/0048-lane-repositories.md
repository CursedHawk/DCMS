# ADR 0048: Service lines own their repositories; environments are switched on; environment exports

**Status:** accepted (2026-12-16), E0 built 2026-12-16 · amends ADR 0044 (one configuration
repository), ADR 0045 (packages, import) and ADR 0046 (lanes)

## Context

The user's feedback after lanes (ADR 0046) and solutions (ADR 0045), 2026-12-16:
- A service line (lane) with its stages should be a git repository of its own, not a set of
  branches in the workspace's one `configuration` repository.
- A workspace's default configuration should be in a repository named `default`.
- Switching environments on should be a step that asks what to call the current service line,
  and renames its repository to match.
- A solution should be easy to make from what an environment holds, and installable in another
  workspace or environment, several per environment. Importing and updating must check
  compatibility first and name what needs a person's decision.
- Once switched on, Environments and Solutions belong in the Workspace menu group.

## Decision

The user's decisions (2026-12-16):
- **One repository per lane.** The main lane's is `default` while the workspace runs production
  alone, then named after the lane. A service lane's is named after it (`HR Service` →
  `hr-service`).
- **A lane's repository follows its renames.** Forgejo keeps a redirect from the old address for
  its web pages, but git over SSH does not follow it (checked on dev 2026-12-17: "Cannot find
  repository"), so existing clones must `git remote set-url` to the new address; the rename
  dialog says so.
- **Existing workspaces are converted automatically**, with nobody asked.
- **Exporting an environment is a way to make a solution**; named solutions stay.
- **Environments and Solutions move to the Workspace menu group** once environments are on.

## E0 as built: a repository per lane

- `EnvironmentLane.RepoFullName`/`RepoId` and `Tenant.LaneReposAt` (migration `LaneRepositories`).
  `Tenant.ConfigRepoFullName` stays the main lane's repository, kept in step with that lane's row.
- An environment's repository is its lane's (`EnvironmentMigrator.LaneRepoNameAsync`); a lane
  without one yet still uses the workspace's. Every git path goes through it: reads, commits,
  previews, deploy requests, approvals, the pointer reconciler (now grouped by repository).
- A service lane's repository is made with its first stage. A stage copied from another lane
  (production, by default) is a root commit holding the source's files, its message naming the
  source and commit: history is shared only within a lane.
- **Deploys stay within a lane.** The API, the deploy job and auto-deploy refuse a source from
  another lane (`environments.errors.crossLane`). A push to a lane's repository auto-deploys and
  previews only among that lane's environments.
- **Access.** Each lane's repository grants and protects only its own environments' branches.
  The webhook, workspace deletion and hook upkeep know every lane's repository.
- **Lanes in the API.** Renaming a lane renames its repository (refused, with the reason, when the
  workspace already has a repository of that name); the main lane's `default` keeps its name until
  environments are switched on (E1). Deleting an empty lane deletes its repository.
- **The conversion** (`LaneRepoConversion`): the main lane's repository is renamed after the lane
  (`default` when the workspace runs production alone; kept when the name is taken), and each
  service lane's branches are pushed, history and all, into a new repository, then deleted from
  the old one. Every recorded commit stays valid. Idempotent and resumable.
- `GET /environments/git/convert` lists each lane's repository and clone addresses; the git panel
  shows one `git clone` per lane; `dcms config clone --lane <name>`.

### E0 deviations from the plan

- **The conversion runs inside the hourly `environments.git-reconcile` job**, not as a job of its
  own: it is idempotent per workspace, and the reconciler already visits each one.
- **Lane repository renames and deletions run in the request**, not as jobs: each is one Forgejo
  call.
- **A workspace's first repository is always `default`**, even when it already has stages: a name
  no code repository takes, so a repository found by it is this one from an earlier try. The
  conversion renames it after the main lane, checking the name is free. Naming it after the lane at
  once could adopt a site's repository of the same name.
- **Deploy requests open on a service lane's branches stay in the old repository** when the
  conversion moves those branches; they need opening again.

## E1 as built: switching environments on, and the Workspace menu

- `POST /api/admin/environments/enable {name}` (CLI `environments.enable`), for a workspace running
  production alone: names the main lane and renames its repository from `default` to the name's
  slug (refused when the workspace has a repository of that name), audited as
  `environments.enabled`. The first stage is then created as any stage is.
- The console's "Set up environments" (the empty state and the header button while production
  runs alone) asks for the service line's name, showing the repository name it will get, then opens
  the new-stage dialog.
- **Menu.** Solutions moved from Extend to the Workspace group; Environments joins it once the
  workspace has stages (`/environments`). Before that, Environments is the Settings section where
  they are switched on. Each address redirects to the other when it is the wrong one for the
  workspace, so links stored in jobs and notifications keep working. Environment changes refresh
  the menu.

### E1 deviations from the plan

- **No `EnvironmentsEnabledAt` column.** "Enabled" stays "has stages besides production", which the
  request routing already means by `HasEnvironments`; the enable step is what makes the first
  stage, so the two agree. A workspace that deletes every stage is production-only again: the
  Settings section and the enable step come back, and its repository keeps its name.
- **Two calls, not one job:** naming (one Forgejo rename) is a request; the first stage is the
  existing create, which already runs as a job.
- **Stored link paths still say `/settings/environments`**; the redirect sends them on.

### Fixed in E1

- The lane conversion deleted moved branches through Forgejo's API, which can answer 404 for a
  branch pushed moments earlier (Forgejo's branch table catches up asynchronously), leaving it in
  the old repository. Branches are now deleted by `git push :branch`.

## E2 as built: an import that asks first and never half-applies

- **The plan finds what the deployment would refuse**, as blockers naming the item and the fix:
  each kind's own validation (`invalidItem`), a plugin the workspace may not use (`pluginDenied`),
  an app's settings that do not fit this platform's version of its plugin (`pluginSettingsInvalid`),
  an app address an environment link already holds (`addressLinked`), beside what it found before.
- **Questions are not blockers.** A plan item that needs a person carries `choices`:
  - `take` or `keep`: it is here outside any solution (a take-over), or this environment edited it
    since its last commit and the package changes it too (`localEdit`);
  - `rename` or `skip`: it clashes with what another solution owns here, or an app address held by
    another plugin's app (`ownedByAnother` is no longer a blocker).
- `ImportChoices.Decisions` (`kind/key` → `take` | `keep` | `skip`) answers them. The import refuses
  (`decisionNeeded`) before writing anything while one is open; `skip` leaves the item out of the
  package; `take` and `keep` become the deployment's review resolutions (`overwrite` / `skip`).
- **No half-applied first install:** when readying or deploying a solution's first install fails,
  the install, the solution and its repository are taken away again (`AbandonAsync`).
- The wizard's review groups "Can't import yet", "Needs your decision" (rows open on their field
  diff, with the choices as a radio group; a clash's Rename or Leave it out) and what will change;
  Next waits for every answer. The CLI: `dcms solution import … --decide kind/key=take|keep|skip`.

### E2 deviations from the plan

- **"Edited here" is the install's uncommitted change**, not a three-way merge against the installed
  version's tag; `keep` leaves this environment's value, which then shows as its own change.

### E2 follow-up (2026-12-18)

- **A setting that does not fit is asked for, not a blocker.** The plan names each one on its app's
  item (`settings`: a JSON pointer into the app's settings and the plugin's message). A value goes in
  `ImportChoices.Settings` (`plugins/key` → pointer → text): written into the package's item before
  planning, as a number, boolean or object where the plugin's schema says so, and checked again by
  the plan. The import refuses (`settingNeeded`) while one is unset, unless the app is `keep`.
  An error naming no setting (a schema-wide rule) stays the `pluginSettingsInvalid` blocker.
  Wizard: fields under the app's row with "Check these values"; CLI: `--setting plugins/app#/pointer=value`.
- **Workspace limits:** sites a package adds beyond the workspace's site limit block it (`overLimit`).
- **Publisher prefix, as warnings** (`ImportPlan.Warnings`): the workspace knows the publisher under
  another prefix, or another publisher here uses the same prefix.
- **Answers belong to one environment and one package:** the wizard asks its decisions and the
  removal tick again when either changes; a plan that fails to load offers a retry.
- **Fixed:** the plan read an app item's `pluginId`/`config`, but items are written `PluginId`/`Config`,
  so `pluginDenied`, `pluginSettingsInvalid` and the other-plugin address clash never fired.

## E3 as built: an environment exported as a solution

- `POST /api/admin/solutions/export-environment` (CLI `solutions.export-environment`) queues the
  `solutions.export-environment` job in the chosen environment: the solution made there, the items
  named (none: everything the environment holds itself) moved into it, committed as "Exported from
  {environment}", and its first version made and packaged. It ends on the solution's Versions tab,
  where the package downloads or publishes to the catalogue.
- In the console, Solutions → **Export environment** (also for a workspace running production
  alone): the new-solution dialog in export mode, with the environment's own items ticked and the
  first version.
- **Re-exporting is a new version.** The items now belong to the solution in the source
  environment, so the next export of them is that solution's next version (Versions → New
  version), which installs elsewhere as an update.

### E3 deviations from the plan

- **The export dialog is the new-solution dialog in a mode**, not a separate wizard, and it exports
  the console's current environment (switch environment to export another).
- **Items of solutions installed there are not offered**; they stay those solutions' (the
  package's manifest already names the solutions it needs).
