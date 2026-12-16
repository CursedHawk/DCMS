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
- **A lane's repository follows its renames.** Forgejo keeps a redirect from the old address.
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
