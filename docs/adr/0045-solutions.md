# ADR 0045: Solutions — portable, versioned sets of configuration

**Status:** accepted (2026-12-09), not yet implemented · supersedes ADR 0044's "one configuration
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

## Consequences

- Each solution moves and versions on its own. A workspace has as many pipelines as it has solutions.
- `Purpose = Service` becomes a label only.
- Every kind gains `References()`. That also completes ADR 0044's promised reference check on
  outside pushes.
- Existing workspaces are converted by a job, with the same pattern as `environments.git-convert`:
  `configuration` becomes solution `main`, which owns every item it holds.
- Existing bare slugs stay as they are; only new items in a prefixed solution are prefixed.

The implementation plan, phases S0–S6, is tracked on the kanban epic.
