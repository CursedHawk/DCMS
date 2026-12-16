# ADR 0047: Plugin versions side by side

**Status:** accepted (2026-12-16) · PV0–PV4 built 2026-12-16 (epic #759) ·
amends ADR 0016 (contract majors), ADR 0043 (plugins taken away), ADR 0045 (solution requirements)

## Context

Every plugin was compiled into admin-api, jobs-worker and content-api and reported `1.0.0`
(`PluginManifest.Create` hardcoded it). `PluginInstance.PluginVersion` was written and never read.
A new release replaced the old behaviour for every workspace at the next deploy, with no notice.

The user asked (2026-12-10) for proper plugin versions: an older version stays supported for a
while after a new release, workspaces are told about updates and about the end of support, and a
version whose support ended stops.

## Decisions (user, 2026-12-16)

1. **Side-by-side builds.** An older version keeps running as its own build, loaded next to the
   current one in its own load context, for the apps still on it.
2. **Pinned per app.** Each app (plugin instance) runs its own version.
3. **Only majors run side by side.** A minor or patch release moves apps forward at deploy (config
   migrated), so an old major still gets fixes as patch releases.
4. **Support windows.** A new major declares how long the major before it stays supported
   (`PluginPreviousSupportDays`, default 90); a platform operator can move a version's end date.
5. **At the end of support** the app is upgraded automatically. Only an app whose upgrade fails or
   needs a person's decision is switched off, data kept, and comes back by upgrading it.
6. **Notices:** in-app notifications, email and console badges and banners: a new version, support
   ending in 30, 7 and 1 days, upgraded automatically, switched off.
7. **A missing or broken old build degrades:** the service starts, only that version's apps
   answer "unavailable", and operators are told.
8. **Operator-installed plugins** get versions in this epic too.

## Design

### Versions and releases (PV0, built)

- A plugin project declares `<PluginVersion>` (default `1.0.0`) and `<PluginPreviousSupportDays>`
  (default 90). `Directory.Build.props` stamps both as assembly metadata on every
  `Dcms.Plugins.*` project that is a plugin; `PluginManifest.Create` reads them from the calling
  assembly, so no manifest repeats them. The registry refuses a version that is not
  `major.minor.patch` (`PluginVersions`).
- **CI** (`scripts/ci/check-plugin-versions.sh`, in the `dotnet` job): a change under a plugin's
  folder, its `admin/` screens included, must raise its `PluginVersion`. Markdown is exempt.
- **Packages** (`PluginPackages`): a zip of the plugin's own assemblies plus `dcms-plugin.json`
  (id, version, assembly, type, SDK major). A built-in plugin's own assemblies are its own and the
  `Dcms.Plugins.*` helpers it references (`Meta.Core`), never an `.Api`: the SDK, shared libraries,
  every `.Api` and third-party packages stay the host's, so contract types are the same `Type`
  across versions. An installed plugin's package is its whole folder. Fixed order and timestamps:
  the same files give the same bytes and hash.
- **Releases** (`platform.plugin_releases`, `PluginReleases`, recurring job `plugins.releases`
  in jobs-worker, hourly): each version the platform runs is packaged into the `dcms-plugins`
  bucket under `{id}/{version}/{sha256}.zip` and recorded once with its hash. The first build of a
  version is the release; a later build of the same version with other bytes is logged and left.
  Each environment fills its own store from what it ran, with no host step.
- **Support ends** are set when a release supersedes others: a new major sets the older majors'
  ends to now + its `PreviousSupportDays`; a newer minor or patch ends its own major's older
  releases at once. An operator override (`SupportEndsOverride`) wins (PV3 adds the console).
- **The app's version travels.** `PluginInstanceContext.PluginVersion` (an init property, so an
  older build still binds) carries the pinned version. Promotion and solution packages export it
  (`version`, left out at 1.0.0 so files written before stay unchanged), and an apply refuses a
  version newer than the platform runs (`environments.errors.pluginTooNew`).

### Runtime side by side (PV1, built)

All of it behind `Plugins:SideBySide`, on in docker-compose since PV2: off, every app runs the
current build whatever it is pinned to.

- **Which build** (`PluginVersionHost`): an app pinned to the current major runs the compiled-in
  build; one pinned to an older major runs the newest released build of that major. It is loaded
  on first use: its package cached in an owner-only folder (`Plugins:VersionCache`), checked
  against its recorded hash on every load, unpacked into a fresh owner-only folder and loaded into its own `PluginVersionLoadContext`,
  which takes the package's own assemblies and the host's copy of everything else.
- **Its services** (`PluginVersionServices`): a container of its own in which every host
  registration is forwarded -- singletons to the host's root, the rest to the host scope in
  force (`PluginVersionScope`, set per request or job by `PluginVersionScopes`) -- and then the
  build's own `ConfigureServices`, whose registrations win. What it registers for the host stays
  in there unused: hosted services, gates, hubs come from the current build.
- **Routes** (`UseDcmsPluginVersions`, in admin-api and content-api after authorization): the
  host's route table holds the current builds; an older build's instance routes are mapped into a
  table of their own with its container, and the middleware switches a request for an app on it
  to the matching route, its route values and its services. Only a route the current build also
  maps is switched (the host's authorization ran on it; the older route's own policies run too).
- **Contracts, hooks, events, jobs, OpenAPI**: a provider app's contract comes from its build; a
  hook interceptor from the build of the plugin's newest app here; plugin events and jobs run once
  per build in use (`PluginHandlerRunner.RunVersionsAsync`), each with the build's own handler and
  the app when it serves one; each app's API description from its build.
- **Screens**: the `plugin-admin-bundles` CI job builds every built-in plugin's admin screens as a
  standalone bundle (`dcmsPluginAdmin`); jobs-worker ships them (`plugin-admin/{assembly}/`) and
  packs them into each release as `admin/`, as an installed plugin's are. `/api/admin/plugin-ui`
  says which build serves each app and where an older build's screens are
  (`/api/admin/plugin-ui/assets/{id}@{version}/`); the console loads them for that app.
- **Degrade**: a build that cannot be had (no release, wrong hash, a load failure) answers 503
  `plugin_version_unavailable` for its own apps and is tried again after a minute; another
  plugin's lookups across apps (`GetAll`, `TryGet`) leave it out.
- **Installed plugins**: `{id}@{version}` folders; the newest runs, the older ones are released.

### Upgrades (PV2, built)

- **Steps** (`IPluginUpgrade`, listed in `PluginManifest.Upgrades`): one per major left behind,
  `FromMajor` n to n+1. `MigrateConfig` is pure, `NeedsDecision` names what a person must settle,
  `MigrateDataAsync` moves the app's own data and must be safe to run twice. A major with no step
  moves its apps with their settings as they are.
- **Plan** (`PluginUpgrades.Plan`, `GET /api/admin/plugins/instances/{id}/upgrade`, CLI
  `plugins.upgrade-plan`): the steps from the app's major to the current one, run on a copy of its
  settings; what needs deciding; and problems -- a step that threw, or settings the new schema
  refuses.
- **Run** (`POST …/upgrade`, CLI `plugins.upgrade`): the `plugins.upgrade` job in jobs-worker
  re-plans, runs the data steps, then saves settings and version in one write and switches back on
  an app the end of support switched off. Audited as `plugin.instance.upgraded` /
  `plugin.instance.upgrade-failed`. Refused with nothing changed when the plan has problems; an
  unattended run (PV3's sweep) is refused by a decision too.
- **`DisabledForUpgrade`**: its own column, because the availability pass switches
  `DisabledByPlatform` apps back on every minute; it leaves these alone, and enabling one by hand
  answers 409 `upgrade_required`.
- **Deployments carry the version**: promotion and solution imports pin the target app to the
  version of the app they came from, so an upgrade travels with its deployment.
- **Console**: the app header shows the app's own version and, when it is behind, "Update to x",
  which opens the plan (decisions, problems, the new settings) and follows the job.

### Support lifecycle (PV3, built)

- **When a major's support ends**: its newest release's date -- set when a newer major is
  released (`PreviousSupportDays` after it), or the date an operator chose instead in the
  platform console (Plugin versions; `PUT /api/platform/plugins/releases/{id}/{version}/support`,
  null resets, audited as `plugin.release.support-changed`).
- **The sweep** (`plugins.support`, hourly in jobs-worker) walks every app behind the version the
  platform runs:
  - on an older minor of the current major: the unattended `plugins.upgrade` job moves it forward
    (it already runs the current build);
  - on an older major: `plugin.version.available` once per version; `plugin.version.support-ending`
    at 30, 7 and 1 days before the end (once each); after it, the unattended upgrade.
- **Unattended upgrade**: done -> `plugin.version.upgraded`; refused (a decision to make, settings
  that do not fit) or failed -> the app is switched off (`DisabledForUpgrade`), data kept, and
  `plugin.version.disabled`.
- **Notices** reach the members holding `plugins:manage` in the app's environment, and the same
  news goes to them by email, only when the notification is new (its dedupe key).
- **Console**: the app header warns when support ends within 30 days, and says why an app is off.

### Safeguards (PV4, built)

- **Packages name the plugin version they need**: a solution manifest's `requires.plugins` entry is
  `id`, or `id@>=x.y.z` when its apps run past the first version; an import plan into a platform
  running an older one is blocked (`pluginTooOld`).
- **Migration guard**: a migration marked `[DropsPluginSchema("forms", "2.0.0")]` is refused by the
  migrator (`PluginSchemaGuard`) while any app is pinned below 2.0.0 or a release below it is still
  supported; the deploy fails before data is lost and says why.
- **Binary surface**: `ApiSurfaceTests` (PluginSdk.Tests) holds `Dcms.PluginSdk.Abstractions` and every
  `Dcms.Plugins.*.Api` to the surface recorded in `tests/Dcms.PluginSdk.Tests/ApiSurface/`: a removed or
  changed member, or an interface member without a body, fails the build. Additions are recorded with
  `DCMS_UPDATE_API_SURFACE=1 dotnet test tests/Dcms.PluginSdk.Tests --filter ApiSurfaceTests`.

## Consequences

- Every change to a plugin needs a version bump. A patch bump is one line in the csproj.
- Within a contract major, `.Api`, SDK and `Dcms.Shared.*` changes must stay binary-compatible:
  old builds bind to the host's current copies. A new record property is an `init` property, never
  a constructor parameter; a new interface member has a default implementation.
- Platform-owned tables are shared by every version: expand, then contract once no supported
  version reads the old shape.

## Deviations from the plan

PV4:
- **A recorded surface instead of ApiCompat**: package validation needs a published baseline package
  and a second compile; the snapshot test needs neither and checks the same breaks (plus interface
  members without a body).
- **`Dcms.Shared.*` is not held to a surface**: older builds reach it only through the SDK's
  services; kept to "add, never change" by review.
- **No CI job loading old releases**: releases live in each environment's own store, not in CI.
- **No `pluginUpgradeRequired` blocker**: a deployment pins the target app to the source app's
  version (PV2), so there is nothing to upgrade first.

PV3:
- **Minor and patch moves happen in the hourly sweep**, not during the deploy.
- **The platform console does not count the apps pinned to each version**: platform-api's role has
  no grant on the `plugins` schema (by design); tenants' consoles say it per app.
- **No operator summary of failed upgrades**: each one is audited (`plugin.instance.upgrade-failed`,
  in the platform audit log) and the tenant is told.
- **No "update available" badge in the Marketplace or app lists**; the app header carries it, and the
  notification links there.

PV2:
- **No advisory lock, no single transaction around data steps.** The job ledger already runs one
  job per dedupe key (app, from, to); data steps go through the plugin's own contracts, which keep
  their own transactions, so they must be idempotent instead and the settings + version write is
  last. A retry re-plans from where the app is.
- **No changelog in the dialog yet**: releases carry none; the plan shows the new settings instead.
- **`?dryRun=` is a GET** of the plan rather than a flag on the POST.

PV1:
- **Lazy loading, no route matcher policy.** Older builds load on first use, not at startup, and
  their routes live in tables of their own that a middleware switches to after routing, rather
  than in the host's table behind a matcher policy (the tenant is not known while routing runs).
- **Events an older build alone subscribes to are not delivered.** Consumers are started from the
  current builds' subscriptions; an older build is known only once loaded.
- **Operators learn of a failed load from the error log**, not a platform notification: content-api
  cannot raise one. PV3's sweep adds the notice.
- **The screens' menu entries are the current build's**; only the screens' code is the older one's.
- **Releases recorded before the bundles existed** (every 1.0.0 on dev, 2026-12-16) carry no
  screens; an app on such a build gets the current screens.

PV0:

- **No GitLab package registry copy.** The plan kept a copy of each package in CI; each
  environment's bucket plus the write-once hashed row is the record, so CI uploads nothing.
- **A rebuilt version with other bytes is logged, not alerted.** Deterministic builds still differ
  when a referenced helper changes; the first build stays the release either way.
- **Moved to PV1:** `{id}@{version}` folders for installed plugins and the built admin bundles of
  built-in plugins, both only needed once old versions load. **Moved to PV3:** changelogs.
