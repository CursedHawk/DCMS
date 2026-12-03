# ADR 0042: Per-tenant limits — platform defaults with overrides set from the platform console

**Status:** accepted (2026-12-03) · kanban epic #694, items #695–#699

## Context

Before this, a tenant had only three settings of its own:
- the media storage quota (`tenancy.tenants."StorageQuotaBytes"`);
- its status (active or suspended);
- its AI agent policy (`ai.tenant_ai_settings`: turn limits, compaction, prompt overrides).

Every other limit was a code constant or a deployment-wide setting that no deployment overrode. That covered AI tokens per day, Functions concurrency, emails per hour, environments, WebSocket connections and the Dynamic Apps caps. So the platform console could not give one tenant more, or less, of anything else.

The user's decision (2026-12-03): **overrides only**. Every limit keeps a platform default, and a tenant may have its own value; there are no plans or tiers yet. The first set covers AI usage, Functions, workspace size and messaging.

## Decision

**One catalogue, one column, one reader.**
- `TenantLimits` (`src/Shared/Dcms.Shared.Data/Tenancy/TenantLimits.cs`) lists every limit:
  - key, group, title, description, unit;
  - **default** (null is unlimited);
  - **min** and **max** for an override.

  The defaults are the single source. The old constants (`RunWorker.PerTenant`, `ConfigValidator.MaxTables`, `PublicEndpointsLimits.MaxWritesPerHour`) now read the catalogue or are gone.
- `tenancy.tenants."Limits"` (jsonb, null) holds **only the overrides**, `{ "<key>": number }`. A key that is absent means the default. Unknown keys and non-numbers in it are ignored.
- `ITenantLimits.GetAsync(tenant, key)` returns the effective value. It caches each tenant's overrides for 60 s per process. So a console change applies **within a minute** everywhere, with no message to miss, and at once in admin-api, which drops its copy on save.
- **Console routes:**
  - `GET` and `PUT /api/admin/tenants/{id}/limits`, console only (`ConsoleCaller`, `.NotForCli`), delegated by platform-api under `platform:tenants:read` and `platform:tenants:write`.
  - `PUT` replaces the whole set. Each key and value is checked against the catalogue.
  - The change is audited as `platform.tenant.limits.changed`, with the set before and after.
  - `GET` also reports use where it is exact and cheap: environments, members, and sites in the fullest environment.
- **Refusal text:** a refusal names the limit and says to ask the platform (`TenantLimits.Refusal`).

### Where each is enforced

| Limit (default) | Enforced in |
| --- | --- |
| AI tokens per day (5M), calls per person per minute (60) | `AiQuota` in ai-gateway. 0 tokens turns AI off for the workspace. |
| Functions queued runs at once (2) | `RunWorker.ClaimSql`: read from `tenancy.tenants` inside the claim, so replicas agree |
| Functions HTTP runs at once (4) | `InvokeEndpoint`: gate per tenant and limit, so a changed limit starts a new gate |
| Longest run (300 s), memory per run (256 MB), keep warm at most (24 h) | `FunctionRunner` clamps the function's own values |
| Web requests (50) and emails (20) per run | `HostCalls` |
| Public calls per app per minute (3000) | Functions `SiteEndpoints` |
| Sandbox memory (768 MB) and CPUs (2) | `FunctionRunner` → `sandboxSize` in the start message → script-runner → `PUT /function-sandboxes/{key}?memoryMb=&cpus=` → sandbox-runner. sandbox-runner holds them to 4 GB, 4 CPUs and the host's CPU count; size is part of the "current shape", so another size restarts the sandbox. |
| Environments (10) | environment create |
| Sites per environment, members (unlimited) | site create; invitation create and accept |
| Dynamic Apps tables per app (100), record indexes (128) | `ConfigValidator` (through `ConfigurationService`); `AutomationWorker`, whose "nothing changed" state includes each tenant's cap |
| Largest upload (1 GB) | `MediaIngestService`, under the platform's 1 GB hard cap |
| Emails per app per hour (1000) | `PluginEmail` |
| Live WebSocket connections per server (2000) | `WebSocketsHub` |
| Public Dynamic Apps writes per client per hour (120) | Dynamic Apps `PublicEndpoints`. Role holders at one address get ten times it together. |

The storage quota stays where it was (`StorageQuotaBytes`), shown on the same Limits tab. The AI agent policy keeps its own table and tab.

Removed: the `Ai:Limits:*` settings, `Plugins:websockets:MaxConnectionsPerTenant`, `DCMS_FN_MEM` and `DCMS_FN_CPUS`. None was set by any deployment.

## Consequences

- **No new table**, so no RLS, `TenancyMigrator` or `TenantUsageMap` registration. Every service reads `tenancy` with the app role, and ai-gateway now registers the tenancy data for it.
- **A limit change is not instant** in services other than admin-api: up to a minute.
- **A sandbox size change restarts** that tenant environment's sandbox on its next run. A run in flight on the old one fails.
- **"Per server" limits** (HTTP runs, WebSocket connections) multiply with replicas. Nothing deploys replicas yet.
- **Plans or tiers** can be added on top later as another layer under the overrides, without changing an enforcement point.
