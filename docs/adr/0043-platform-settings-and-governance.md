# ADR 0043: Platform settings and governance from the platform console

**Status:** accepted (2026-12-04) · kanban items #701–#708

## Context

After ADR 0042 the console could set a workspace's limits but nothing platform-wide. Several things were startup constants or deployment config that no deployment set:
- who may register;
- password, lockout and session rules;
- retention periods;
- the platform AI model.

There was also no way to:
- create a workspace from the console, or give a deleted one a grace period;
- take a plugin, a site kind or own domains away from one workspace;
- tell everyone about maintenance.

The user's decisions (2026-12-04):
- Everything suggested except defaults for new workspaces; MFA is a separate epic.
- **Invite-only** means the address has a pending workspace invitation.
- **A plugin taken away** stops working with its data kept, and works again when allowed.
- **Delete** suspends at once and purges after a grace period, with restore possible until then.

## Decision

### One settings store

- **Storage:** `platform.settings` (`Key`, `Value` jsonb, `UpdatedAt`, `UpdatedBy`) holds only the overrides, as `tenancy.tenants."Limits"` does. It has no `TenantId`, so no RLS.
- **Catalogue:** `PlatformSettings` (`Shared.Data/Platform/PlatformSettings.cs`) is the single source of keys, defaults, ranges and choices.
  - Only text settings may look like a secret; a unit test guards it.
  - API keys stay in Vault.
- **Reader:** `IPlatformSettings` is a synchronous snapshot, because the edge middleware, identity's option hooks and cookie events read it on the request path. `PlatformSettingsRefresher` keeps it current:
  - loads at start (5 s timeout);
  - re-reads every 60 s;
  - re-reads at once on `platform.settings.changed` (TENANCY stream).

  Registered by `AddDcmsPlatformSettings` in admin-api, jobs-worker, identity, edge, platform-api and ai-gateway.
- **Owner:** platform-api serves `GET`/`PUT /api/platform/settings` under `platform:settings:manage`. The console's Settings page renders the catalogue.
- **Read access:** `dcms_edge` and `dcms_identity` read `platform.settings` (`CrossSchemaGrants`, plus the init scripts). `dcms_identity` also reads `tenancy.invitations`.

| Group | Settings |
| --- | --- |
| Workspaces | deletion grace period (30 days), invitation lifetime (7 days) |
| Who may join | `signup.mode` open/invite/closed, allowed domains, email confirmation |
| Security | password length, lockout attempts and minutes, browser session length, access and refresh token lifetimes, Google sign-in |
| Features | default plugins not offered, site kinds, own domains, use of the platform AI key |
| AI | default model, offered provider kinds |
| Announcements | message, level, target workspaces |
| Maintenance | on/off, message |
| Retention | audit log (400 days, at least 90), finished jobs, read notifications, AI conversations, IDE agent runs |

### Workspace lifecycle

- **Console routes:** create, rename, transfer, schedule deletion and restore (`TenantConsoleLifecycleEndpoints`). Creating sends the owner an invitation, because identity's users are not looked up from admin-api.
- **Deleting** (console or owner): suspends the workspace and sets `DeletionScheduledAt`.
  - The jobs-worker `tenants.purge` job (hourly) purges once the grace period has passed.
  - Restore clears the date and leaves the workspace suspended.
  - Resume refuses while a deletion is scheduled.
- **Permissions:** creating and transferring need `platform:tenants:lifecycle`; renaming needs `platform:tenants:write`.
- **Invitations:** accepting one requires the signed-in email to match it. Before this, anyone holding the link could join.

### Who may join, and security policy (identity)

- **`SignupGate`** decides registration and a first Google sign-in.
  - Invite mode looks up a pending invitation with raw SQL under `app.scope=platform`.
  - Invite mode always requires a confirmed address, so nobody can register first with an invited person's address.
- **Email confirmation:** `DcmsUser.EmailConfirmationRequired` is set at registration only, so switching confirmation on locks nobody out. `DcmsUserConfirmation` refuses only those accounts.
- **Lockout:** `DcmsUserManager` copies `IdentityOptions` with the platform's lockout values. It never mutates the singleton.
- **Passwords:** `PlatformPasswordValidator` enforces the platform minimum over a floor of 8.
- **Session length:** checked in `OnValidatePrincipal` from a sign-in time kept in the cookie.
- **Token lifetimes:** set per principal when it is built.

### Workspace features

- **Storage:** `tenancy.tenants."Features"` holds overrides over the `features.default.*` settings. `ITenantFeatures` caches them for 60 s. Console: the tenant page's Features tab.
- **A denied plugin is switched off, not filtered.** `PluginAvailability` sets `Enabled = false, DisabledByPlatform = true` on its apps and reverses exactly those when it is allowed again.
  - Why: about a dozen readers check `Enabled` directly, so a filter in one store would have missed them.
  - It runs at once from the console and every minute in jobs-worker (`PluginAvailabilityWorker`).
  - Adding or enabling a denied plugin is refused, and the marketplace marks it "Not offered".
- **Site kinds** are checked at site create, and **own domains** at domain create.
- **AI:** ai-gateway refuses provider kinds the platform does not offer, and refuses the platform key where a workspace may not use it.

### Announcements and maintenance

- **Banner:** both SPAs show `PlatformNoticeBand`.
  - The admin reads `GET /api/admin/platform/notice`. When a workspace is named, it answers only that workspace's members, so a targeted announcement reaches no one else.
  - The console gets the banner on `/api/platform/me`.
- **Maintenance mode** is in the edge. Every request except GET, HEAD and OPTIONS gets 503 with the platform's message, except:
  - the platform console's host;
  - sign-in paths (`/account`, `/connect`, `/.edge`, `/.well-known`, `/realm`);
  - SuperAdmins.

  Background work is unaffected.

### Retention

- **Platform-wide periods** (table above) are read at each pass. The removed config keys: `Audit:RetentionDays`, `Jobs:RetentionDays`, `Notifications:RetentionDays`, `Ai:ConversationRetentionDays`, `Ai:IdeRunRetentionDays` and `Analytics:RetentionDays`. No deployment set any of them.
- **Per workspace**, as ADR 0042 limits: analytics events (90 days), function runs (30 days), successful HTTP runs kept per function (1000). Each sweep reads every workspace's override in SQL, filtered first by the shortest, so with no overrides it scans what it scanned before.
- **Destructive work never runs on catalogue defaults alone.** Audit retention, the jobs, notification and AI sweeps, the workspace purge and the plugin reconcile all wait for `IPlatformSettings.LoadedAt`. A default shorter than what the operator set would otherwise delete what they chose to keep.

### More limits and support tools

- **New ADR 0042 limits:**
  - AI providers (20);
  - functions per app (200);
  - API keys per app (100);
  - own domains per environment (unlimited by default).
- **Users page:** "Send password reset" (the forgot-password email, linked on the auth host) and "Sign out everywhere" (every session and token, without a lock). Both are SuperAdmin-only, like the other user actions, and audited.

## Not done, and why

- **Static-site bundle sizes** stay platform constants: a bundle is held in memory, so a workspace could only be given less.
- **Realm hosts (50)** follow a client paging limit (`SiteGatePublisher`), not an entitlement.
- **Live-chat rates** guard against abuse per address and per conversation; they are not workspace allowances.
- **Per-workspace audit export:** the admin's own export already serves it to a SuperAdmin opening the workspace.
- **`ai.cheapModel`:** nothing reads a cheap model.
- **Known gaps:**
  - the apps that depend on a denied plugin keep running;
  - render modes are not checked when an environment is copied;
  - ~~an unconfirmed invite-mode account still gets its Forgejo mirror~~ — closed: an account that must confirm gets its mirror on its first sign-in after confirming.

## Consequences

- A settings change applies at once in the service that saved it, and within a minute everywhere else (60 s poll, NATS push sooner).
- A new platform-wide number goes in the `PlatformSettings` catalogue; a new per-workspace number in `TenantLimits`. Never a constant or a config key.
- A service that reads platform settings must register `AddDcmsPlatformSettings`. Shared registrations must not pull in something that needs it: `AuditRetention` is registered by jobs-worker alone for this reason, because a shared registration broke DI validation in content-api.
