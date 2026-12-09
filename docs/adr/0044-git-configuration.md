# ADR 0044: Git is the source of truth for configuration and code

**Status:** accepted (2026-12-08), built (2026-12-09); its single configuration repository is superseded by [ADR 0045](0045-solutions.md) · kanban epic #716 (items #717–#749)

## Context

ADRs 0026 and 0028 move configuration between environments through the database:
- `environment_baselines` holds what each environment last received;
- `environment_migrations` holds each cut migration (`before` / `after` per item);
- a deployment replays the source's migrations in order.

Code lives in Forgejo, but as **one repository per site or Functions app per environment**. The same code therefore has a different commit id in each environment, and a deployment re-commits the files (`PutTreeAsync`, `ApplyRangeAsync`, `TransplantAsync`).

The user wants git to be the source of truth, with the full use of git: branches, history, people working on their own heads, outside tools.

The user's decisions (2026-12-07/08):
- **Two things, not one repository.**
  - **Code:** each site or Functions app keeps its own repository, but one repository shared by all environments.
    - It has a readable name and every member of the workspace can see it.
    - People work on their own heads until they push.
    - Production keeps `release`, and publishing branches still map to domains.
  - **Environment configuration:** one configuration repository per workspace.
    - Each environment follows a branch, with no naming rules.
    - Configuration holds **pointers** to code commits.
- **Working tree plus commits, never automatic.** The console edits the environment's shared working tree, and the edit is live at once. A person commits, whole or in part, with a message. Commits merge into other branches, and that merge is the deployment.
- **Uncommitted code is asked about.** On commit or deploy, if a pointed-at repository has uncommitted IDE drafts or unbuilt commits, the user decides.
- **Variables for per-environment values.** Files use `${{ vars.NAME }}` / `${{ secrets.NAME }}`, and each environment stores the values. The same commit deploys everywhere.
- **Content in git is opt-in.**
- **Free layout.** Items are found by `kind` + stable `id`, never by path or file name. A rename or move never deletes and recreates, because Dynamic Apps records must survive.

## Decision

### The model

| git | DCMS |
|---|---|
| working tree | the environment's live rows, read through `IEnvironmentConfigKind.ExportAsync`; shared by everyone in that environment |
| index / HEAD | `environment_baselines` becomes the decoded tree of HEAD, plus `CommitSha`; `environments.HeadCommit`, `environments.Branch` |
| commit | today's cut (`EnvironmentMigrator.CutAsync`), writing a commit instead of a migration row |
| merge = deployment | a three-way merge **per item on decoded trees** (`Review()` + `JsonMerge.ThreeWay`), a merge commit on the target branch, then the kinds apply the tree's difference |
| revert / reset | rollback / withdraw |

**The runtime never reads git.**
- Plugin instances, Dynamic Apps revisions, roles, sites and domains are read from their tables exactly as today.
- Git writes run only in jobs-worker jobs.
- admin-api reads the database cache, and Forgejo for history.

**Git's text merge is never used on configuration.** It breaks JSON. Git stores, diffs and keeps ancestry; DCMS merges.

**Never in git:**
- secret values (only `${{ secrets.X }}` references);
- business records (only system-table rows);
- members, media binaries, audit, analytics, jobs and build artifacts.

### Files

- **One JSON object per file:** `{"kind", "id", "key", "spec"}`, in canonical form: sorted keys, LF, 2-space indent, trailing newline.
- **Paths are free.** The reader walks every `*.json` and ignores files without `kind`, `README*` and `.dcms/`.
- **Default paths** are hints only; an item keeps the path it already has.
- **Dynamic Apps:** a model is split into `app.json` plus one file per table, relationship, choice set, view and flow. Each part carries its stable GUID from `AppConfig` as its `id`.
- **SDK:** kinds keep their value contract. An optional `IConfigFileCodec` on `IEnvironmentConfigKind` does the splitting.
- **Renames:** a kind that can rename (`SupportsRename`; roles first) gives each item its row id (`LocalId`). The baseline records them (`environment_baselines.IdsJson`), so a key that changed on the same row is one change carrying `previousKey`: applied by renaming, rolled back and undone by renaming back. A kind that can't rename has keys that never change. The file layout of P1 (each item's config id and path) lives on the same baseline row, because the baseline is the cached HEAD.

### Variables

- **Storage:** `tenancy.environment_variables` holds the values, with secrets under the Transit key `dcms-environment-secrets`.
- **On apply:** each expression is resolved and its binding recorded. Live rows hold the resolved values.
- **On export:** an unchanged bound value is written back as its expression, while a console override shows as a change.
- **Secrets:** allowed only in declared `secrets` blocks, written through the existing secret stores, and never exported.
  - The block is an item's top-level `$secrets` (`{name: "${{ secrets.NAME }}"}`); plugin instances and API connections keep secrets (`IEnvironmentConfigKind.ApplySecretAsync`).
  - Setting a secret, and changing which secrets an item takes, needs `environments:secrets` in that environment: the item decides where a secret goes, so using one is as good as reading it. Deployments are checked the same way.
  - A new environment copies its source's plain variables, never its secrets.

### Order of writes

Git and the database can't share a transaction. Every write job:
1. writes the commit object;
2. applies the change to the database;
3. pushes with `--force-with-lease`;
4. moves `HeadCommit` and the baseline.

`tenancy.config_deployments` logs each step. A reconciler in jobs-worker finishes a deployment left half done, or re-reads the tree and raises an alert. It never touches uncommitted edits, because those are legitimate.

### Code repositories

- **Repositories and names:** one per site or Functions app, `tenant-{slug}/{key}`, listed in `tenancy.code_repos` by Forgejo repository id. That id survives a rename.
- **Branches:**
  - `main` is the shared head.
  - People keep their own branches.
  - Each environment has a `CodeBranch`: `release` for production, `env/<name>` for the others. Only the platform bot may push to one.
  - Publishing branches still map to domains.
- **Deploying:**
  - A deployment moves the environment's code branch to the pointer commit: a fast-forward when possible, otherwise a merge with `git merge-tree`, where a conflict refuses the deployment.
  - A build for a tree that was already built is reused. This applies only to git-backed render modes, whose build depends on the tree alone.

### Full git

- **Outside pushes:** a push to the configuration repository is validated: decoding, per-kind validation, references, variables, a secret scan and a dry-run review. The result is posted as a Forgejo commit status.
- **Deploy requests and approvals:**
  - A deploy request is a Forgejo pull request.
  - An environment can require approvals and green checks, or deploy automatically when its source moves.
  - Branches can create preview environments.
  - The deployer still vouches for what the deployment grants, as today.
- **CLI and mirrors:** `dcms config` gives command-line access, and push mirrors copy to GitHub or GitLab.

### Rollout

- **Phase 0:** works on today's engine.
- **From phase 1:** everything waits behind `Tenant.GitConfigAt`.
- **Converting a tenant:** the job `environments.git-convert` builds a history whose merge bases leave "pending" exactly as it was. The old `environment_migrations` rows stay read-only as the history from before git.
- **Order:** test1 first, then hr-system, then the per-environment code repositories are unified into one.

## Consequences

- One commit id names the same code in every environment, so deployments and rollbacks become pointer moves and builds are reused.
- **Removed:** the per-environment code repositories (archived, not deleted), the cross-repository transplants, and in time the migration rows.
- **Clone URLs change** for non-production repositories. `dcms link` updates local remotes.
- **Kinds without rename support** refuse renames.
- **Plugin config may not hold environment-specific ids.** It uses site keys and variables, starting with Google Analytics.
- **Supersedes:** the "migration rows and baselines" parts of ADR 0026 and the history parts of ADR 0028. Ownership policies, links and data copiers stay.

## As built (2026-12-09)

Decisions taken while implementing phases 4 and 5, beyond the plan above:

- **Outside commits enter only through `BranchSourceAsync`.** It accepts a branch only if it is a plain
  branch name that matches the target's `BranchSources` and is not an environment's branch, and it
  re-checks every first-parent commit's tree itself. The `dcms/validate` commit status is for
  people only: anyone who may push can set it.
- **Approvals are given in DCMS, not read from Forgejo reviews.** A reviewer's email in Forgejo is
  theirs to change. `environments.approve-deploy` is human-only and records a bot review naming
  the approver's DCMS user id, on the request's exact head. The deployer's own approval never counts.
- **Auto-deploy** runs as the commit's author only for environment branches, which only the
  platform writes. Every other branch opens a deploy request.
- **Preview environments** are feature environments on `preview/<branch>`. They fork from the
  first stage's committed state, with no data copied, and deploy each checked push as the
  platform. Deleting the branch deletes the environment.
- **Mirrors** are Forgejo push mirrors: Forgejo keeps the token and DCMS stores nothing. Addresses
  are checked when a mirror is added, not on each push. An egress firewall on Forgejo is required
  before production.
- **Content in git** is `Tenant.ContentInGit` (app/type globs), applied to export, baseline, tree
  encode and tree decode alike. Narrowing it therefore never reads as unpublishing. Copies into a
  new environment stay whole.
- **Deployments run in git only** (GC2.6, 2026-12-09). Cut, pending, deploy, rollback and withdraw
  refuse an environment not in git (`environments.errors.notInGit`) instead of falling back to the
  migrations engine, which is gone. A new workspace queues `environments.git-convert` when it is
  created, and the 15-minute pointer check queues it again for any workspace still outside git
  (one whose dry run names blockers is logged, not queued). Copying into a new environment and
  exporting still work before conversion, which lays a branch for every environment there is.
- **The migration rows are the deployment log**, the role the plan gave `config_deployments`: who
  cut or deployed which commit (`CommitSha`), with what resolutions, and what was rolled back.
  Pending never reads them except to offer a rolled-back commit again. No second table was made.
- **Each git operation reads the environment's head from the database** first: the object may come
  from `EnvironmentStore`'s 30-second cache or from before a cut made in another process.
- **There is no `tenancy.code_repos` table.** A code repository is named on the rows that use it
  (`sites.sites.GitRepoFullName`, `sites.repo_bindings.RepoFullName`); the unification renames it
  and moves every row onto it.
- **A feature's pending is its own first-parent chain** since its fork point, less what the target
  already holds by any merge. Every other source reads its main line from the merge base.

