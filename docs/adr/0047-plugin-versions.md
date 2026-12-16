# ADR 0047: Plugin versions side by side

**Status:** accepted (2026-12-16) · phase PV0 built 2026-12-16, PV1–PV4 planned (epic #759) ·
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

### Runtime side by side (PV1, planned)

`VersionedPluginLoadContext` loads a package's own assemblies first and takes the host's copy of
everything else; an older version gets a child container over the host's services plus its own
`ConfigureServices`; the registry answers per version; a matcher policy routes `/api/{slug}` and
`/api/admin/plugins/{slug}` to the app's version; events and timed jobs run once per version in
use, each seeing only its own apps; host-level parts (hubs, auth schemes, gates, hosted workers)
come from the current build only. Behind `Plugins:SideBySide`, off until PV2.

### Upgrades (PV2), lifecycle (PV3), safeguards (PV4), planned

`IPluginUpgrade` chains config and data migrations, with a dry run and a jobs-worker job under a
lock; `DisabledForUpgrade` (not `DisabledByPlatform`, which the availability pass re-enables
every minute); an hourly support sweep with the 30/7/1-day notices, email, auto-upgrade and the
switch-off; release dates and overrides in the platform console; update badges and banners in
admin; `id@>=x` solution requirements; a migration guard refusing to drop what a supported old
version reads; ApiCompat on the SDK and every `.Api`.

## Consequences

- Every change to a plugin needs a version bump. A patch bump is one line in the csproj.
- Within a contract major, `.Api`, SDK and `Dcms.Shared.*` changes must stay binary-compatible:
  old builds bind to the host's current copies. A new record property is an `init` property, never
  a constructor parameter; a new interface member has a default implementation.
- Platform-owned tables are shared by every version: expand, then contract once no supported
  version reads the old shape.

## Deviations from the plan

- **No GitLab package registry copy.** The plan kept a copy of each package in CI; each
  environment's bucket plus the write-once hashed row is the record, so CI uploads nothing.
- **A rebuilt version with other bytes is logged, not alerted.** Deterministic builds still differ
  when a referenced helper changes; the first build stays the release either way.
- **Moved to PV1:** `{id}@{version}` folders for installed plugins and the built admin bundles of
  built-in plugins, both only needed once old versions load. **Moved to PV3:** changelogs.
