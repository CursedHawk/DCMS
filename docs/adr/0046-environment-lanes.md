# ADR 0046: Environment lanes and the working context

**Status:** accepted (2026-12-11), built 2026-12-16 · amends ADR 0028 (service environments) and
ADR 0045 (solution pipelines, link references)

## Context

Working with solutions was confusing (user, 2026-12-11). What the console showed:
- **Where am I?** One small pill in the top bar, red for an environment *named* production,
  blue otherwise, with a flat list mixing pipeline stages, features, previews and services.
- **Services had no stages.** A service environment (`EnvironmentPurpose.Service`) sat outside the
  pipeline as one environment. People think of a service as its own line of stages, like the
  website's development → staging → production.
- **Where do new things go?** Which solution new items join was set per environment on a
  solution's Settings tab only, and silently meant Main when that solution was not installed there.
  No item page said which solution owned it.

## Decision

The user's decisions (2026-12-11):
- **Environments are grouped into lanes.** The main lane is the workspace's own (development →
  staging → production). Each service has a lane of its own with its own stages (hr-dev → hr-live).
  Feature and preview environments belong to the lane of the stage they branched from.
- **Links pair stage to stage across lanes.**
- **The new-items solution stays per environment** but is always visible and changeable.
- **A context strip and lane colours**, not a loud band.

### Model

- `tenancy.environment_lanes` (`EnvironmentLane`: name, colour token, order), the workspace's.
  The main lane's id is the tenant id, as production's is.
- `TenantEnvironment.LaneId`, null for the main lane (`Lane => LaneId ?? TenantId`). `Order` is
  the position within the lane; the lane's last stage is its **live** stage, derived, not stored.
  A lane with environments cannot be deleted (FK restrict), nor can the main lane.
- `EnvironmentLaneConversion` runs at every startup (idempotent): main lanes for every workspace,
  each `Service` environment becomes the one stage of a lane of its own (lane id = its id) and turns
  into a `Stage`, and features follow their source's lane. `EnvironmentPurpose.Service` stays in the
  enum only so a row an older instance writes during a rolling deploy still loads.

### Rules

- Creating a stage takes a lane and a position. The new stage takes from the one before it and the
  next takes from it in its place; the lane is renumbered (live = 0). Production stays the main
  lane's last stage; a service lane may gain a new live stage. `service: true` (the old flag) makes a
  one-stage lane named after the environment.
- A feature (and a preview) is in its source's lane; its source takes it back (the merge), as before.
- `promotesFrom` — of an environment and of a solution's pipeline — may name only environments of the
  same lane. What was set across lanes before stays until changed.

### Stage pairing

`EnvironmentLanes.Paired` measures how far a stage is from its lane's live stage (a feature as the
stage it branched from) and takes the stage as far from live in the target lane, clamped to its
first. Production pairs with a service's live stage; staging and development with the ones before.

A link into another lane of **more than one stage**, to the stage paired with the linking one, is
exported as `@{that lane's live stage}`. Each environment resolves it to its own paired stage, so
development's link to hr-dev and production's to hr-live are the same configuration. An explicit
link-reference binding still wins. Links into one-stage lanes keep their plain names, so nothing
converted changes its configuration.

### Console

- `@dcms/ui` `LaneTrack`/`LaneStationMark` with six lane colours (harbor, lagoon, ochre, heath, fern,
  slate; light and dark values). Production is the live station (double ring), never red: red stays
  the destructive colour.
- The top bar's switch groups environments by lane, temporary environments under their stage.
- A **working-context strip** under the top bar: lane, the stage on its line, "1 of 3", and
  "New items join [solution ▾]" — changed from there, with "Install a solution here…". The fallback
  to Main when the preferred solution is not installed here is shown, not silent.
- `GET /api/admin/solutions/owners` and an **owner chip** ("In CRM") on roles, connections, apps,
  sites and content.
- Settings → Environments is a lanes board: a lane per row, add a stage at a position, branch a
  temporary environment from a station, new service lane, rename and recolour.
- The environment policy is worded "Deploy-only here"; "Managed" is left to solution installs.
- Focus-mode editors (no strip) carry a lane chip in their header. The platform console's
  environment table names each environment's lane.
- Reordering refuses to move a stage past production, or production before a stage.

## Consequences

- Converted workspaces see each former service as a lane of one stage; nothing deploys differently.
- A link into a service lane changes key (`hr` → `@hr-live`) the first time that lane gets a second
  stage: a real change in what the link means, shown as such.
- Moving an environment between lanes is not supported: delete it and create it in the other lane.
