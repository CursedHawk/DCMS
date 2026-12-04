# Runbook

## Local development

Prereqs: .NET 10 SDK, Node 24 + pnpm, Docker Desktop.

```sh
docker compose up -d --build   # infra + all services
./scripts/smoke.ps1            # asserts health + provisioning
pnpm dev:admin                 # admin SPA with hot reload on :5173
```

Dev ports: admin SPA 5000 (container) / 5173 (vite), identity 5001 (and 8080 for
the OIDC issuer alias), admin-api 5002, content-api 5003, media-worker 5004,
site-builder 5005, site-host 5006, ai-gateway 5007, platform-api 5008,
platform-spa 5010, Postgres 5432, Redis 6379,
NATS 4222 (monitor 8222), MinIO 9000 (console 9001), Vault 8200, Mailpit 8025
(SMTP 1025). email-worker and Forgejo publish no host port. Telemetry ports are
listed in [`infra/observability/README.md`](../infra/observability/README.md).

Dev credentials (compose only): Postgres `dcms`/`dcms-dev`, MinIO
`dcms`/`dcms-dev-secret`, Vault root token `dcms-dev-root`. Seeded platform
admin: `admin@dcms.local` / `Admin!23456` (override via
`Identity__SuperAdmin__Email` / `__Password`).

### Auth / OIDC (Phase 2)

The identity service (OpenIddict on ASP.NET Core Identity) issues signed JWT
access tokens. Resource servers (admin-api audience `dcms-admin-api`,
ai-gateway audience `dcms-ai-gateway`) validate them with JwtBearer against the
discovery document. The admin SPA uses authorization code + PKCE
(client `dcms-admin-spa`); admin-api → ai-gateway uses client credentials
(client `dcms-admin-api`, scope `dcms.ai`).

**Issuer hostname.** Browser and backend containers must reach identity at the
*same* URL so the token issuer and `jwks_uri` resolve for both. Compose uses the
network alias **`dcms-identity:8080`**. For SPA login to work end to end under
compose, add to your hosts file:

```
127.0.0.1 dcms-identity
```

Then the SPA (served at :5000) authenticates against `http://dcms-identity:8080`
and the backend services reach the same host via internal DNS. For pure
`dotnet run` local dev (no compose) everything is on `localhost` and no hosts
entry is needed (identity on :5001, SPA dev server on :5173).

### Tenancy (Phase 3)

admin-api owns the `tenancy` schema (tenants, domains, memberships, roles,
permissions, invitations) and applies its migration on startup
(`Tenancy:Migrate`). The current tenant is selected per request via the
`X-Dcms-Tenant` header (tenant uuid); content-api resolves tenants by Host.

Key endpoints (all under `/api/admin`, JWT-protected): `POST /tenants`
(SuperAdmin; optional `ownerUserId`/`ownerEmail`), `GET /tenants`,
`GET /me/tenants`, `GET|POST /roles`, `GET /members`,
`POST /members/{id}/roles`, `POST /invitations` + `POST /invitations/accept`,
`GET|POST /domains` + `POST /domains/{id}/verify`. Permission checks use
`RequirePermission(...)`: effective permissions are resolved from
`tenant_role_permissions`, cached in Redis (`perm:{tenantId}:{userId}`, 5 min),
invalidated directly on role change and via the `membership.changed` event.
SuperAdmins bypass tenant permission checks.

The header is a *request*, not a claim — `TenantStore` resolves it by identifier and
cannot know who is asking. `TenantMembershipMiddleware` therefore sits between
`UseMultiTenant` and `UseAuthorization` and 403s any authenticated caller who names a
tenant they are not a member of, so an endpoint guarded by a bare
`RequireAuthorization()` is not cross-tenant by default. SuperAdmins pass; the one
exemption is `POST /invitations/accept`, marked `AllowNonMemberTenant` because
becoming a member is the point of the call (it reads the tenant from the invitation
token, never from the header). Domain verification reads a TXT
record `_dcms-verify.{hostname}`; set `Domains:AutoVerify=true` in dev to skip DNS.

### Plugins & CMS (Phase 4)

admin-api owns the `plugins` + `cms` schemas (migrated on startup alongside
tenancy). Plugin instances: `GET /api/admin/plugins/catalog` (manifests),
`GET/POST/PUT /api/admin/plugins/instances`, `POST .../{id}/{enable|disable}` —
config is validated against the manifest's JSON Schema (JsonSchema.Net). CMS
authoring: `GET/POST /api/admin/content`, `PUT /api/admin/content/{id}` (each
save is a new immutable version), `POST .../{id}/publish|unpublish`. Publishing
pins `PublishedVersionId` and writes a `content.published` outbox row in the same
transaction; the OutboxDispatcher relays it to NATS.

Delivery (content-api): `GET /api/{instanceSlug}/{contentType}[/{itemSlug}]`
serves published content, resolving the tenant from `X-Dcms-Tenant` (Phase 4) /
Host (Phase 8) and the instance by slug; plugins opt in via
`MapContentList`/`MapContentGetBySlug` (recorded into the PluginRouteTable at
startup). Reads are Redis-cached (`t:{tenant}:c:{instance}:…`) with a per-instance
generation counter; the ContentCacheInvalidator consumes `content.published`/
`content.unpublished` to delete the item key and bump the counter.

### Media (Phase 5)

admin-api `POST /api/admin/media` (multipart, ≤1 GB; images ≤50 MB; refused past the tenant's storage cap, 5 GB unless the platform console sets another): content-sniffs by magic
bytes, re-encodes images through libvips (strips EXIF/IPTC/XMP), stores the
original at `dcms-media/tenants/{tenantId}/{assetId}/original.{ext}`, writes a
`media_assets` row and dispatches `media.process.image`. media-worker consumes
it, generates the webp ladder (320/640/1280/1920 + thumb, skipping widths above
the source), stores variants, writes `media_variants`, marks the asset Ready and
emits `media.processed`. content-api serves bytes at
`GET /api/media/{assetId}/{variant}` (variant = `original` or a kind like
`webp-640`) proxied from MinIO with immutable cache headers; `IMediaResolver`
turns an asset id into its variant URLs for plugins. Image processing
(sanitizer, webp ladder, sniffer) is covered by in-process unit tests; the full
upload→worker→serve round-trip is a Testcontainers integration test.

### Video & audio (Phase 6)

media-worker also consumes `media.process.video` and `media.process.audio`.
Video → FFMpegCore/ffmpeg HLS ladder (1080/720/480, H.264+AAC, 6s segments,
skipping heights above the source) with a hand-written `master.m3u8` + a poster
frame; the whole tree is uploaded under the asset's `hls/` prefix and the
playlists + poster are recorded as variants (`hls-master`, `hls-720`, …,
`poster`). Audio → AAC `audio.m4a` + a downsampled `peaks.json` waveform, with
duration stored in the asset metadata. content-api serves HLS at
`GET /api/media/{assetId}/hls/{file}` (m3u8 `max-age=60`, segments immutable,
Range supported); audio variants stream via the existing variant endpoint.
Plugins: VideoGallery (`video`), VideoStreaming (`stream`), AudioLibrary
(`track`). HLS serving (incl. Range 206) is a Testcontainers test; the ffmpeg
transcode test self-skips unless a full ffmpeg (with libx264) is on PATH.

### OpenAPI + scheduled publishing (Phase 7)

content-api serves the per-tenant spec assembled from enabled plugin instances:
`GET /api/openapi.json` / `.yaml` (Redis-cached, ETag = config hash, supports
`If-None-Match` → 304) and a Scalar viewer at `GET /api/openapi`. Each operation
description embeds the admin-authored instance description so AI tools see the
intent of each instance. The cache key includes a hash of instance
slugs/configs/versions, so config changes self-invalidate.

Scheduled publishing: `POST /api/admin/content/{id}/schedule {publishAt}` queues
a `scheduled_publishes` row for the current draft version. `ScheduledPublishWorker`
polls (`Scheduler:PollSeconds`, default 15) and claims due rows with
`FOR UPDATE SKIP LOCKED` inside a transaction, publishing each exactly once
across replicas via the same content.published outbox path.

### Site hosting — Mode A (Phase 8)

admin-api owns the `sites` schema (sites + site_builds). Site editing:
`GET/POST /api/admin/sites`, `PUT /api/admin/sites/{id}/definition` (component
tree JSON), `POST /api/admin/sites/{id}/publish` (snapshots the definition into
a build and emits `site.publish.requested`). Domains link to a site via
`POST /api/admin/domains/{id}/site`.

The publish job is routed by render mode — `site.publish.requested.staticfiles`,
`.staticprerender` or `.reactapp` — and site-builder drains those on **separate consumers**:
`site-builder-prerender` takes Mode A, `site-builder-git` Mode B and `site-builder-static` Mode C. They cost two
orders of magnitude apart (measured on vps1: ~340 ms, ~1 s and ~30 s), and JetStream delivers
in order, so on one consumer a Mode C publish behind a running Mode B build had a p95 of
**34.8 seconds** while its minimum stayed at 338 ms. Which lane is backed up is the "Queue
depth by lane" panel on the Site builds dashboard; `nats consumer report SITES` says the same
thing from the command line. `DCMS_BUILD_CONCURRENCY` sizes the git lane (default 1 — a Mode B
sandbox holds two of four cores), `DCMS_BUILD_CONCURRENCY_PRERENDER` the Mode A one (default 2) and
`DCMS_BUILD_CONCURRENCY_STATIC` the static one
(default 2). Lane membership lives in `src/Services/Dcms.SiteBuilder/SiteBuildLane.cs`.

site-builder consumes the publish job and
prerenders the component tree to static HTML **in C#** (`SiteRenderer` — layout
primitives render directly, data-bound/plugin components become hydration
placeholders; no Node dependency), uploads artifacts to
`dcms-sites/{tenant}/{site}/{build}/`, sets the active build and emits
`site.published`. site-host resolves the request Host → verified+linked domain →
active build, serves artifacts from MinIO (SPA fallback to index.html, in-memory
route cache invalidated on `site.published`), and reverse-proxies `/api` + `/hub`
to content-api (YARP `IHttpForwarder`) injecting `X-Dcms-Tenant`. Mode B
(generated React app) is wired in Phase 10. The renderer is covered by
in-process unit tests; the full publish→render→serve-by-domain path is a
Testcontainers test.

### Website editor (Phase 9)

`packages/editor-core` holds the component-tree schema plus immutable tree ops
(insert/remove/move/update, cycle-safe) and snapshot undo/redo (vitest-covered).
`packages/site-components` is the component registry (layout primitives + plugin
components with prop JSON schemas, `requiredPluginId`, and binding contracts).
The admin SPA editor (`apps/admin/src/editor`) wraps a `zustand` store over
editor-core: a `@dnd-kit` palette (drag-to-add + click-to-add, filtered to the
tenant's enabled plugins), a selectable canvas, a prop inspector generated from
each component's schema, a data-source binding picker (plugin instance), page
switcher, undo/redo, and Save (`PUT .../definition`) / Publish
(`POST .../publish`). Run `pnpm --filter @dcms/editor-core test` for the
editor-core unit tests.

### AI gateway + generation + Mode B (Phase 10)

ai-gateway exposes an internal `POST /v1/chat` (dcms.ai client-credentials).
`IChatProvider` has two implementations: `AnthropicProvider` (official `Anthropic`
SDK) and `OpenAiCompatibleProvider` (the `OpenAI` SDK with a base URL — covers
OpenAI, Ollama, LM Studio). `AiProviderResolver` picks the provider from the
workspace's `ai.providers` (the one picked for the conversation, else the default;
ADR 0035), decrypting its API key via Vault Transit at call time, falling back to
the global defaults in Vault KV (`secret/dcms/ai-gateway` → `Ai:Defaults:*`).
Providers are managed at `/api/admin/ai/providers` (keys are encrypted on write via
Transit and never returned); every call adds to `ai.usage`, charted at
Settings → AI usage. AI editor generation: `POST /api/admin/ai/generate/component`
and `.../site` assemble a prompt from the component contract + the tenant's
enabled plugin instances, relay it to ai-gateway, and return validated JSON.
Mode B sites: site-builder's `ReactAppBuilder` materializes the AI/editor file
map and builds it. A Mode B project is untrusted code, so install + build run in
an ephemeral, per-build **sandbox container** (see below), never in the builder
process. Install runs `--ignore-scripts` (no package lifecycle code executes) and
may fetch dependencies from the registry; the build (`vite build`, which executes
site `vite.config`) runs with **no network** and a scrubbed environment, then
`dist/` is uploaded. The OpenAI-compatible provider is covered by an in-process
stub test; Transit and live model calls run against real infra/keys.

#### Mode B build sandbox (security)

Builds are isolated so a malicious site cannot reach platform secrets or other
tenants (see [[git-integration-progress]]):

- **Isolation:** site-builder holds no Docker API. Each build is a workspace in
  `sandbox-runner` (SR3, #683), the only container with the Docker socket: a docker volume at
  `/work` (the tree goes in and `dist/` comes out by `docker cp`, so no host path is shared),
  and each phase is a `docker run --rm` of one fixed profile -- `--cap-drop ALL`,
  `--security-opt no-new-privileges`, `--read-only`, cpu/memory/pids limits, `--network none`
  for the build phase. A caller names only the phase and a `npm`/`pnpm`/`yarn` command. On a
  host where `sudo infra/host/install-gvisor.sh` has been run once, `scripts/deploy.sh` finds
  the `runsc` runtime and every phase runs on gVisor; without it the deploy warns and phases
  run on runc. Leftover workspaces (a runner that died mid-build) are swept by label at the
  next build.
- **Env scrub:** a build sees only the environment `SandboxOptions` sets (HOME, CI,
  npm_config_*), never a platform variable; the dev (unsandboxed) path clears
  `ProcessStartInfo.Environment` the same way.
- **Least privilege:** site-builder no longer gets `*service-env`/`*prod-env`. It
  uses a Postgres role scoped to the `sites` schema (`dcms_sitebuilder`,
  `infra/postgres/init/02-service-roles.sh`) and a MinIO service account scoped to
  the site buckets (`dcms-sitebuilder`, `infra/minio/init.sh`), and holds **no**
  Vault token.

**Deploy steps (in addition to the normal three-file `up`):**

1. Build the sandbox image so the daemon can launch it:
   `docker compose -f docker-compose.yml -f docker-compose.prod.yml -f docker-compose.vps.yml --profile sandbox build site-build-sandbox`
2. Set a strong `FORGEJO_WEBHOOK_SECRET` in `.env` (admin-api now refuses to start
   in Production with an empty/default one); re-register site webhooks afterwards.
3. Optionally set `SITEBUILDER_DB_PASSWORD` / `SITEBUILDER_MINIO_USER` /
   `SITEBUILDER_MINIO_PASSWORD` in `.env`.

**Existing cluster note:** the scoped Postgres role and MinIO account are created by
the init jobs only on a *fresh* data dir. On the already-provisioned vps1, run the
statements in `02-service-roles.sh` against Postgres once, and
`mc admin user add` + `mc admin policy attach` (per `infra/minio/init.sh`) against
MinIO, then redeploy. Until then, temporarily point site-builder back at the
existing creds — but the sandbox + env-scrub already prevent secret exposure.

### Search, Analytics & Visitor Auth (Phase 11)

**Search** — `search` schema with a Postgres generated `tsvector` (GIN) + a
pg_trgm GIN index on title (Npgsql `HasGeneratedTsVectorColumn`). content-api's
`SearchIndexer` consumes `content.published`/`unpublished` and projects
searchable content types (title + text fields) into `search_documents`;
`GET /api/{slug}/search?q=` runs `websearch_to_tsquery` ranked search, tenant-scoped.

**Analytics** — `analytics` schema (events + daily_rollups). content-api
`POST /api/{slug}/collect` (anonymous beacon) publishes `analytics.events`;
admin-api's `AnalyticsConsumer` persists events and increments per-day rollups;
`GET /api/admin/analytics?days=` serves the dashboard (`analytics:read`), filterable by
`site` (a site id, or `none`) and `host`. Hits are attributed to the site site-host resolved
(`X-Dcms-Site`/`X-Dcms-Site-Host`, which the edge scrubs from clients). Each hit is stored once:
the consumer's insert is keyed on the ingest id, so a JetStream redelivery changes nothing.
Crawler User-Agents are dropped at ingest.
Event-table range partitioning is a documented later optimization.

**Google Analytics** — the `google-analytics` plugin holds a GA4 Measurement ID per site in its
instance config (screen "Sites" on its page). Site runtimes ask `GET /api/ga/config` (cached
5 min server-side and in the browser) and load gtag.js only after consent. Nothing to run on a
host: enabling the plugin and filling in an ID is the whole setup. See ADR 0023.

**Visitor Auth** — `visitors` schema (visitor_accounts + visitor_refresh_tokens),
a separate per-tenant identity pool. content-api endpoints
`POST /api/{slug}/{register|login|refresh}` + `GET /api/{slug}/me` use
`PasswordHasher` and `VisitorTokenService` (HMAC JWTs with audience
`dcms.site:{tenantId}` — a token for one tenant fails at another's endpoint;
`Visitor:SigningKey` from Vault in prod). Other plugins gate content with
`VisitorAuthEndpoints.AuthenticateAsync`. The token service is unit-tested
(issue/validate, cross-tenant rejection, tamper rejection).

### Live chat

Live Chat (the `live-chat` plugin, once "AI Chatbot") is support chat: the AI assistant answers
visitors and the team takes over from the console. It has no hub of its own any more (ADR 0037
addendum, #669).

**The widget is served by the plugin** (#679): `GET /api/{app}/widget.js`, embedded in the plugin
assembly (`Site/widget.js`) with the app's slug and its configured heading, greeting and assistant
name appended as the call. Caching is `max-age=300` plus an ETag, so a deploy or a settings change
reaches every site within minutes and no site is rebuilt. Sites place it with:
- the Mode A block **Live chat**, which writes `<div class="dcms-live-chat" data-dcms-live-chat
  data-instance="{app}" …>`; `hydrate.js` loads the script for every app on the page;
- the Mode D component `dcms.live-chat`;
- in Mode B or hand-written pages, the same div plus `<script src="/api/{app}/widget.js" async>`.
  With no div at all, the script puts a launcher in the corner.

Everything on the host is optional: `data-layout` (bubble|inline), `data-position`
(right|left), `data-open`, `data-heading`, `data-greeting`, `data-launcher-label`,
`data-placeholder`, `data-theme` (light|dark|auto), `data-accent`, `data-height`. The widget renders
in a shadow root. It is styled by `--dcms-live-chat-*` custom properties (`accent`, `accent-text`,
`surface`, `text`, `muted`, `radius`, `font`, `shadow`), which default to the site theme's
`--dcms-color-brand` and `--dcms-font-body`, and by `::part()` (launcher, panel, header, log,
message, visitor, reply, form, input, send).

The visitor's widget writes over HTTP to
the app's routes (`POST /api/{app}/chat/conversations`, `POST|GET
/api/{app}/chat/conversations/{id}/messages`; capped per address and per conversation) and listens
on the plugin's WebSockets channel `conversation/{id}` at `/hub/ws?instance={app}`. Agents answer
from the console (`GET /api/admin/chat/conversations[/{id}/messages]`, `chat:read`; `POST
/api/admin/chat/conversations/{id}/messages|close`, `chat:manage`); the console refetches on the
notification hub's `plugin:live-chat:conversations` hint, which jobs-worker relays from
`notify.changed`. Every message is still the plugin's `live-chat.message.received` event (a
visitor's first, `live-chat.conversation.started`) on **PLUGIN_EVENTS**.

### Chat

Chat (the `chat` plugin, ADR 0038) is community chat: the site's members talk to each other.
It is independent of Live Chat; a site can run either or both. One app per environment; every
feature is a switch in its settings (guests off/read/post, direct messages off/members/everyone,
threads, reactions, files and their size, online status and typing, blocked words). Its data is
the `community` schema.

**Members' API**, content-api, `/api/{app}/chat/…`. Who is asking is the site's sign-in (Visitor
Authentication or User Authentication), else a guest token (`X-Dcms-Chat-Guest`, from `POST
/chat/guest {name}`), else nobody. Routes: `me`, `channels` (list, create, `PATCH`, archive, `join`,
`leave`, `read`, `members` with mute and role), `channels/{id}/messages` (page with `before` and
`parentId`; post with `parentId` and `attachments`), `channels/{id}/files` (upload),
`files/{id}`, `messages/{id}` (edit, delete, `reactions/{emoji}`, `report`), `direct`, `people`,
`presence`, and for the app's moderators `reports`, `bans` and `participants/{id}/ban`. Creating
channels is the site permission `chat:{app}:channels:create`, moderating everything
`chat:{app}:chat:moderate`, both granted through User Authentication roles. Channel owners and
moderators run their own channel.

**Realtime** is the plugin's WebSockets channel set at `/hub/ws?instance={app}`: `room/{channel}`
(public channels), `inbox/{subject}` (each member's private channels and direct messages, so a
removal takes effect at once), `typing/{channel}` (browsers publish). Presence is an HTTP
heartbeat held in memory per replica.

**Files** go to the media bucket under `tenants/{t}/environments/{e}/chat/`, sniffed (images, PDF,
plain text), capped by the app's setting (at most 10 MB) and the tenant's storage quota, and are
served to readers of the channel only, with `nosniff`. An upload no message claims is dropped a day
later, the next time its uploader uploads.

**The console**: Chat → Channels and Chat → Moderation, on `/api/admin/plugins/{app}/_chat/…`
(`plugin:chat:read`, `plugin:chat:manage`). The team writes as "Team" without joining. A report
rings the bell of whoever may read the chat; open screens refetch on the `plugin:chat:channels`
and `plugin:chat:reports` hints. Contract `chat.channels@1`; events `chat.message.posted` and
`chat.message.reported` on **PLUGIN_EVENTS**.

**The client is served by the plugin**: `GET /api/{app}/chat.js` (`Site/chat.js`, `max-age=300` plus
an ETag). Sites place it with the Mode A block **Chat** (`<div class="dcms-chat" data-dcms-chat
data-instance="{app}" …>`, loaded by `hydrate.js`), the Mode D component `dcms.chat`, or in Mode B
the same div plus `<script src="/api/{app}/chat.js" async>`. Host options: `data-layout`
(inline|bubble), `data-position`, `data-open`, `data-title`, `data-channel`, `data-height`,
`data-theme`, `data-accent`. Styling: `--dcms-chat-*` custom properties (`accent`, `accent-text`,
`surface`, `text`, `muted`, `border`, `radius`, `font`, `shadow`) and `::part()` (launcher, panel,
header, sidebar, channel, main, log, message, author, reactions, composer, input, send, thread,
members). The client sends the site's visitor token (localStorage `dcms.visitor`) with every call
and to the hub as `access_token`.

### Hardening (Phase 12)

- **RLS** — `RlsConfigurator` puts two permissive policies on every tenant-scoped
  table after migrations: `tenant_isolation` (keyed on the `app.tenant_id` GUC) and
  `platform_scope` (keyed on `app.scope = 'platform'`, the explicit widening for
  cross-tenant work). Defense-in-depth on top of the EF query filters. Services on the
  owner connection are unaffected; `dcms_rls` (read-only, no BYPASSRLS) is what the
  isolation test uses, and `dcms_app` (DML, no BYPASSRLS) is the runtime role the
  services move onto in ADR 0015 phase 4 — every service that reads tenant data runs as it now (admin-api only in production; in dev it migrates at startup and stays the owner). identity runs as `dcms_identity`. Only the migrate jobs connect as the owner, `dcms`. **A service on
  `dcms_app` that shows blank pages or unprocessed jobs has lost its tenant, not its
  data:** move it back by deleting its `ConnectionStrings__Postgres` and `Rls__Enforce`
  lines in `docker-compose.yml` and `docker-compose.prod.yml`, and push. Gate with
  `Tenancy:ApplyRls`. See ADR 0005 and ADR 0015.
- **Rate limiting** — content-api applies a per-client (IP) fixed-window global
  limiter (`RateLimiting:PermitLimit`/`WindowSeconds`, default 600/60 s); `/health`
  and `/hub` are exempt. 429 on exceed.
- **Security headers** — content-api and site-host emit `X-Content-Type-Options`,
  `X-Frame-Options: DENY`, `Referrer-Policy`, and an optional
  `Security:ContentSecurityPolicy`. If that is ever set for site-host, it must allow Google
  Analytics: `https://www.googletagmanager.com` (script) and `https://*.google-analytics.com`
  plus `https://*.analytics.google.com` (connect) — see ADR 0023.
- **CORS** — content-api allows the admin SPA origins (`Cors:AllowedOrigins`,
  default localhost:5173/5000) with credentials, required for the cross-origin
  agent hub connection.

### Audit log

- **Write path** — every service with database access records into
  `audit.audit_outbox` *inside the transaction that commits the change being
  recorded*, so a committed change cannot exist without its audit record.
  `AuditChainWriter` (admin-api) drains the outbox, appends to
  `audit.audit_events` with an HMAC chain, then fans out to the `AUDIT` NATS
  stream for external sinks. Only email-worker (no database) and site-builder
  (confined to the `sites` schema) publish to NATS directly.

- **`Audit__ChainKey` is required outside development.** A ≥32-byte base64 key,
  needed by all six services that own the audit schema (admin-api, identity,
  content-api, ai-gateway, media-worker, site-host). They refuse to start without
  it in non-Development environments, because a chain nobody can verify is
  indistinguishable from a tampered one. Development falls back to a fixed
  built-in key and logs a warning — the chain is **not** tamper-evident there.

  **On vps1 it is an environment variable, not a Vault secret.** Vault there is
  Shamir-sealed and supplementary — the real secrets already come from the
  compose `prod-env` environment — so the key lives in `~/baas-dcms/.env` as
  `AUDIT_CHAIN_KEY` and reaches the containers through the `x-prod-env` anchor in
  `docker-compose.prod.yml`. Vault is the better home for it once the cluster is
  routinely unsealed; until then, `.env` is what actually works.

  ```sh
  # vps1 — generate once, on the server, and never print it
  printf '\nAUDIT_CHAIN_KEY=%s\n' "$(openssl rand -base64 48)" >> ~/baas-dcms/.env

  # Vault-managed installations
  vault kv patch secret/dcms/admin-api Audit__ChainKey="<value>"
  ```

  **Never rotate this key.** Every record written under the old key stops
  verifying the moment it changes, and a chain that fails verification is
  indistinguishable from one that was tampered with. It is append-only
  configuration: back it up with the rest of `.env`, and if it is ever lost,
  the honest response is to record that history before date X is no longer
  verifiable — not to generate a new key and pretend otherwise.

- **What the integrity guarantee is.** `POSTGRES_USER: dcms` is a cluster
  superuser and seven of eight services connect as it, so the append-only
  trigger and the `REVOKE UPDATE, DELETE` can be turned off by anyone holding
  the app's credentials. They stop accidents, not attackers. What an attacker
  with full database write access *cannot* do is recompute the HMAC without the
  Vault-held key — that, plus off-box anchors, is the real control. Verify from
  the SPA (Audit log → Verify chain) or `GET /api/admin/audit/verify`.

- **The schema is created by the deploy, not by hand.** `infra/postgres/init/*`
  runs only on an empty data directory, so this used to need a manual
  `CREATE SCHEMA audit` plus grants on any cluster older than the feature. The
  `postgres-bootstrap` job re-applies those scripts against the running cluster
  on every deploy — they are all idempotent — and `scripts/deploy.sh` runs it
  first of the three migration jobs. The tables, partitions and trigger then come
  from `TenancyMigrator` + `AuditSchemaConfigurator`.

- **The `AUDIT` stream's policy is create-only.** `provision-streams.sh`
  converges an existing stream's *subject list* but never its retention, max-age
  or discard policy: for AUDIT those are compliance properties, and changing
  retention means recreating the stream and discarding its backlog. AUDIT must be
  `limits` retention with `--discard new`; a stream created with work-queue
  retention would allow only one consumer and drop messages on ack. Provisioning
  prints a warning when it finds a mismatch — fix it with `nats stream edit AUDIT`.

- **Two audit subjects, opposite directions.** `audit.submitted` is *inbound* —
  email-worker and site-builder publish there because they cannot reach the
  schema, and `AuditIngestConsumer` in admin-api drains it into the outbox so
  everything reaches the chain by one path. `audit.recorded` is *outbound*
  fan-out, published after a record is chained, for sinks outside the platform.
  Keeping them apart is load-bearing: a writer consuming its own fan-out would
  chain every record twice.

- **Attribution crosses process boundaries as NATS headers**
  (`Dcms-Correlation-Id`, `Dcms-Actor-*`, `Dcms-Tenant`, `Dcms-Causation-Id`).
  None of the event records changed to carry them, and a consumer that ignores
  them behaves as before. Anything restored from them is stamped
  `attribution=propagated`, because a peer's assertion is not an
  authentication — the audit page labels it, and it should stay labelled.

  The two database outboxes bridge the same gap in time rather than space: both
  carry a `ContextJson` column populated at enqueue and restored before publish.
  Without it the chain breaks at the dispatcher's two-second poll, and "the site
  build attributes back to the human who clicked publish" stops working — that
  path runs request → `content_outbox` → dispatcher → JetStream → site-builder.

- **The git webhook is `ActorKind.Webhook`, `attribution=inferred`.** The HMAC
  proves the push came from Forgejo; it says nothing about who pushed. The
  payload's git author is a self-asserted string and is deliberately not treated
  as an identity. A failed HMAC records `security.webhook.rejected`.

- **Existing tenants get `audit:read` on startup.** `OwnerPermissionBackfill`
  grants each tenant's system Owner role every key in `PlatformPermissions.All`
  it is missing. Without it a permission added after a tenant was created reaches
  new tenants only, so the audit page would ship to an installation where nobody
  can open it and no error says why. Idempotent, additive only — a role someone
  narrowed by hand is a decision, not drift — and it records what it granted.

- **Export is itself audited, before a byte is written.** `audit.exported`
  carries the filter and the row cap; the response is a stream, so recording it
  afterwards would mean recording it after the data had already left. NDJSON, not
  CSV: a truncated download stays a valid prefix, and CSV would have to flatten
  the diff and the metadata, which is most of what an export is for. Needs
  `audit:export`, which is separate from `audit:read` on purpose.

- **A record another tenant owns answers 404, not 403.** "That id exists but is
  not yours" is itself a disclosure. Platform-scope records (sign-ins) resolve
  through membership and come back with a restricted whitelist projection — no
  resource, no HTTP detail, no metadata — so tenant A cannot learn which other
  workspaces a shared account touched.

- **Never delete audit rows.** Tenant purge deliberately excludes the `audit`
  schema; an integration test asserts it. Retention drops whole monthly
  partitions instead, and each month is a self-contained chain so dropping one
  breaks nothing.

- **Field values are default-deny.** `AuditRedactionDefaults` is an explicit list
  of the entity types whose values may appear in a record. A type not on it still
  produces a record — action, actor, table, which fields changed — but with the
  values withheld. Add a table or a column and it discloses nothing until someone
  has read the list and decided otherwise. Three further nets inside an opted-in
  type: a per-type deny list, `[AuditSensitive]`, and a name heuristic
  (`password`, `secret`, `token`, `hash`, `apikey`, `ciphertext`, `credential`,
  `private`, `salt`, `signature`). Records carry the `RedactionVersion` that
  produced them, so a blank field years from now is still interpretable.

- **A missing `UseDcmsAuditInterceptors(sp)` is silent.** Registering the
  interceptors in DI is not enough — EF Core does not resolve interceptors from
  the application container by itself. A new `DbContext` whose `AddDbContext`
  omits that call will commit changes and record none of them, without an error.
  `AuditInterceptorDiscoveryTests` saves through every context and asserts the
  buffer drained; add the new context to its list.

- **Set-based statements record shape, not content.** `ExecuteUpdate` and
  `ExecuteDelete` never load the rows they change, so there is no before-image to
  record and there will not be one — reading first would double every delete on
  the platform to serve the log. The interceptor records the table, the statement
  shape and the affected row count. Where that is too thin, the call site wraps
  the block in `scope.SuppressBulkCapture()` and records something better: the
  tenant purge writes one manifest of per-table counts, a role update reads the
  old permission set before replacing it. `AuditBulkStatementCoverageTests` fails
  the build if a file issues such a statement without mentioning `IAuditRecorder`
  or `AuditScope`, so the decision cannot be skipped by accident.

- **The purge writes its intent before it acts.** `tenant.purge.started` goes
  through `RecordNowAsync`, which propagates a sink failure — a purge that cannot
  be recorded does not happen. `tenant.purged` follows with the count manifest. A
  start with no matching finish means a purge died partway through, and it is the
  only way to find that out: the rows that would have shown it are the ones that
  were deleted.

#### Sealing, retention and alerting

- **`AuditMaintenanceWorker` runs hourly in admin-api, and once at startup.** Its
  pass is: create partitions ahead of the writer → seal finished months → drop
  expired partitions → publish metrics → check for omissions. A job that fires
  once a month is a job nobody notices has stopped, and one that has to run at
  midnight on the first misses a month whenever a deploy lands badly. Every step
  is idempotent, so running it sixty times too often costs sixty no-ops.

- **The chain's unique index is per-partition, never on the parent.** Postgres
  requires a unique index on a partitioned table to include the partition key,
  and adding `OccurredAt` to `("ChainKey","Period","Seq")` would defeat the
  constraint — two rows could then claim one `Seq` at different instants. So each
  partition carries its own `UX_audit_events_<month>_chain`, created by
  `AuditSchemaConfigurator.EnsureChainIndexesAsync`, which runs at startup and in
  every hourly maintenance pass over *all* partitions. The practical consequence:
  **a partition created by hand — backfilling an old month, say — has no chain
  index until that method next runs.** Writes still serialise on the chain-head
  row lock, so the index is a backstop rather than the primary control, but do
  not leave a partition without it. Re-running it is one idempotent statement.

- **Sealing happens before dropping, always — that order *is* the safety
  property.** `AuditChainSealer` verifies a finished month, then writes an
  `audit.chain_anchors` row holding the sequence range, the row count, the first
  and last hash, and an HMAC over all of it. That anchor is what lets a month
  whose rows are gone still be shown to have been intact. Dropping first and
  anchoring never would turn retention into evidence destruction.

- **A month that will not seal is never dropped.** A segment refuses to seal
  precisely when its chain does not verify, so the partition that most needs
  looking at is the one retention leaves alone. Look for
  `Refusing to seal audit segment …` at `Critical`, and
  `Keeping audit partition for … : N segment(s) are not sealed.` at `Warning`.

- **Anchors are logged as well as stored, at `Critical`.** The line
  `AUDIT ANCHOR {chain}/{period} seq A-B rows N hash … hmac …` is not an error;
  the level is a routing instruction, so the line leaves Postgres for stdout and
  whatever collects it. **An anchor that exists only in the database it attests
  to is not an off-box anchor** — if these lines are not being shipped somewhere
  outside the cluster, the third integrity control is not actually in place.

- **Anchors are never dropped**, by retention or by tenant purge.
  `PartitionDroppedAt` is stamped on the anchor when its rows go, so a gap in the
  months is visible as a gap rather than as an absence.

- **Retention is the platform setting `retention.auditDays` (console → Settings), default 400.** Rows are removed only by
  `ALTER TABLE … DETACH PARTITION` followed by `DROP TABLE`. The drop is itself
  recorded as `audit.partition.dropped`.

- **`ProducerSeq` gaps are the check the chain cannot perform.** A chain over
  records that were silently dropped verifies perfectly — deleting the tail of a
  chain leaves a valid chain. Each process stamps a `ServiceInstance` and a dense
  counter, and `AuditGapDetector` compares the counter's range against the rows
  that arrived. The hourly check looks back 6 hours and stops 5 minutes short of
  now, because a process that has taken a sequence number but not yet flushed
  looks momentarily like a gap at its own tail; the windows overlap so nothing is
  skipped. A gap reads:
  `Audit gap: {service} instance {id} issued sequence A-B but only N record(s) arrived`.

- **Metrics, meter `Dcms.Audit`,** exported through the existing OpenTelemetry
  wiring when `OTEL_EXPORTER_OTLP_ENDPOINT` is set:

  | Metric | Alert when |
  |---|---|
  | `dcms.audit.recorded` | it **flat-lines** during known traffic — a silent audit log looks exactly like an idle platform, which is why the absence is the alarm rather than a spike |
  | `dcms.audit.sink_failed` | > 0 — each one now survives only in a `Critical` log line |
  | `dcms.audit.chain_broken` | > 0, ever — this is an incident, not a threshold |
  | `dcms.audit.producer_gap` | > 0 outside the 5-minute settle window |
  | `dcms.audit.outbox_depth` | sustained growth: the writer has stopped |
  | `dcms.audit.writer_lag` | > 15 min — the worker already logs `Critical` at that point |

- **Verifying by hand:** `GET /api/admin/audit/verify` for the current tenant, or
  the SPA's *Audit log → Verify chain*. Every failing exit of the verifier
  increments `dcms.audit.chain_broken`, so a finding cannot be discovered on one
  operator's screen and nowhere else.

### Load and stress testing

`loadtest/` is the harness: eight scenarios covering the delivery plane, hosted
sites, the admin plane, the publish pipeline, media processing and site builds,
pointed at an environment by profile and leaving an evidence bundle behind.
See [`loadtest/README.md`](../loadtest/README.md) — it carries the procedure for
reading a bundle and the list of open bottleneck hypotheses.

```sh
export DCMS_LOADTEST_USER=… DCMS_LOADTEST_PASSWORD=…      # a platform SuperAdmin
node loadtest/seed/provision.mjs --env vps1
./loadtest/run.sh --env vps1 --scenario delivery --vus 10 --duration 2m
node loadtest/seed/teardown.mjs --env vps1
```

Two things to know before the first run:

- **content-api's per-IP rate limit is 600 req / 60 s**, in-process, so any run
  above ~10 req/s from one source measures the limiter rather than the platform.
  `RATE_LIMIT_PERMITS` raises it for a measurement window; put it back afterwards
  and re-assert it with the `ratelimit` scenario.
- **Access tokens live ten minutes**, so `run.sh` refuses an authenticated run
  longer than eight. `delivery`, `sitehost` and `ratelimit` need no token and are
  the ones to soak with.

(This replaces the Phase 12 `scripts/load-smoke.js` smoke, which covered two
cached content-api reads; the `delivery` scenario is its superset.)

## In-app notifications

The bell in the admin SPA. Notifications are raised by durable consumers in admin-api
that translate already-published events, so most producers were untouched. See
[ADR 0009](adr/0009-in-app-notifications.md).

- **Nothing to do by hand.** The `notifications` schema and its `dcms_rls` grants are in
  `infra/postgres/init/*`, which `postgres-bootstrap` re-applies on every deploy; the
  tables come from `TenancyMigrator`; the `NOTIFY` stream comes from `nats-init`. All
  three run before any service is rolled, and a failure stops the deploy. Push to
  `master` is the whole procedure.

  (The `dcms_rls` grant is the part that looks optional and is not. The app connects as
  the table owner, so skipping it breaks nothing visible — it breaks the RLS isolation
  test, which is the thing that proves one tenant cannot read another's notifications.)

- **The `NOTIFY` stream** carries `notify.>` with `limits` retention. Provisioning
  converges subjects on an existing stream but not retention, so if this one somehow
  exists as a work queue it warns and you fix it with `nats stream edit NOTIFY` — a work
  queue would permit only one consumer per subject filter.

- **The hub is at `/api/hub/notifications`, not `/hub/...`.** That is deliberate: it
  rides the existing `/api/*` route to admin-api, so **no route change was needed**
  and the edge did not have to be restarted. `/hub/*` on the admin host still goes to
  content-api for chat. Both are exempt from rate limiting.

- **The backplane channel prefix is `dcms-notify`.** content-api's chat hub uses
  `dcms-chat` on the same Redis. If notifications ever appear in the chat console or
  vice versa, these have collided.

- **No Redis connection string means no backplane**, silently, exactly as for chat. With
  more than one admin-api replica that shows up as "some admins get the toast, some do
  not" — the consumer wrote the row on one replica and the push never left it. The bell
  still fills in on the next fetch, which is what makes this easy to miss.

- **Nothing appearing at all?** In order: is the `NOTIFY`/`SITES_EVENTS`/`MEDIA_EVENTS`
  stream present (`nats stream ls`); are the durables consuming
  (`nats consumer report SITES_EVENTS` — look for `admin-api-notify-*`); and does the
  tenant have anyone holding the gating permission? The last one is not an error and is
  logged at Debug: a notification with no audience is dropped, by design.

- **Seeing the same notification several times?** It is almost certainly not the
  notification layer. The dedupe key names the *fact* (`site.published:{buildId}`), so
  duplicates mean the fact genuinely happened more than once — a producer whose job
  outlived its JetStream `AckWait` and was redelivered mid-flight, doing the work again.
  Check `nats consumer info <STREAM> <durable>`: if `delivered.consumer_seq` runs well
  ahead of `delivered.stream_seq`, that consumer is redelivering. `ack_wait` is in
  nanoseconds; the JetStream default of 30 s is far too short for a site build or a video
  transcode. The fix is `AckWait` plus an `AckHeartbeat` around the work, not a longer
  deadline alone — see `Dcms.Shared.Messaging/AckHeartbeat.cs`.

- **A burst of stale notifications right after deploying a new consumer** is the
  `*_EVENTS` backlog: those streams keep seven days and a brand-new durable starts at the
  beginning. New consumers are created with `DeliverPolicy.New`, and
  `NotificationConsumerBase.MaxEventAge` (24 h) drops anything older regardless — delivery
  policy is immutable on a durable that already exists, so the age guard is what covers
  the ones already out there.

- **Retention** is 90 days after a notification is read or dismissed
  (the platform setting `retention.notificationsDays`), swept daily under an advisory lock so one replica
  does the work. Unread notifications are never swept.

## Retired JetStream durables

A durable consumer outlives the code that bound it, and an orphaned one holds the stream's
ack floor down forever — the stream keeps every message behind it and grows without bound,
while every outward sign says the deploy went fine.

`provision-streams.sh` ends with a `retire_consumer` list and clears them on every deploy,
so this is no longer a chore anybody has to remember. **When you delete a durable's binder
or convert it to an ephemeral consumer, add a line there** — that is the whole procedure.

The one entry today is `SITES/site-host-cache`: `site-host` used to bind a shared durable
and now uses an ephemeral ordered consumer, so every replica sees every `site.published`
rather than one replica seeing each.

`SITES/site-builder` is queued behind it, commented out. It is the pre-split publish subject's
lane: nothing publishes to `site.publish.requested` any more, but a message written by an
admin-api from before the split still needs a consumer during the rolling deploy that
introduces it — `SITES` is work-queue retention, so a message no filter matches is never
delivered *and* never removed, and the build would sit in Queued until the reaper failed it.
The lane logs a warning for every message it drains, so before uncommenting that line, check
whether it has caught anything in the last release.

## Production profile

Run **without** the dev override, and always with the full overlay set — a
partial `-f` set silently drops overrides and has caused an outage on this host:

```sh
scripts/deploy.sh --check    # validate first; changes nothing
scripts/deploy.sh            # roll and health-gate

# or, by hand:
C="docker compose -f docker-compose.yml -f docker-compose.prod.yml -f docker-compose.vps.yml"
$C up -d
```

Differences from dev (`docker-compose.prod.yml`):

- **`auth.highgeek.eu`** is where the identity service lives, and the only place it
  does. The OIDC endpoints, discovery and JWKS, the login/register/reset pages and
  the external-login callbacks are all served there; the consoles' own hosts serve
  no authentication at all any more. It is also the **token issuer** — what every
  service validates `iss` against — so `AUTH_HOST` is not merely an address:
  changing it invalidates every token minted before the change, which is one forced
  re-login and unavoidable when authentication moves.

  Three things follow from it having its own host, and all three bite in a way that
  is only visible in a browser console:

  1. **CORS is load-bearing now.** The SPAs are no longer same-origin with the token
     endpoint, so `Cors__AllowedOrigins__n` on identity has to name each console's
     origin. A missing one is a sign-in that fails silently.
  2. **Google's authorized redirect URI moved** to `https://$AUTH_HOST/signin-google`
     and must be updated by hand in the Google Cloud console. Google rejects a
     callback to a URI it does not know, so Google sign-in stops until it is.
  3. **It needs its own DNS A record.** The edge will not get a certificate for a
     name that does not resolve here, and the platform's own hostnames bypass the
     tenant allow-list precisely so this one can be issued at all.
- **`edge`** (`Dcms.Edge`, YARP + Kestrel) is the public ingress, owning `:80`/`:443`
  and terminating TLS for the platform hostnames and every tenant custom domain. It
  asks `site-host` `GET /internal/tls-allowed?domain=…` before ordering a certificate,
  so one is issued only for a verified+linked domain. Certificates live in
  `edge.certificates` with the private key encrypted through Vault Transit; ACME email
  via `ACME_EMAIL`, directory pinned per-host (vps1 sets the real one in
  `docker-compose.vps.yml`).
- **Vault** runs in real server mode (`infra/vault/server/config.hcl`, file storage, no
  dev root token). The operator runs `vault operator init` + unseal on first boot
  and provisions the KV/Transit paths + per-service AppRoles (layout mirrors
  `infra/vault/init.sh`). The dev seeding job is a no-op. Services set
  `DCMS_REFUSE_DEV_VAULT=true`, so a service pointed at a dev-mode root token
  **fails fast** instead of running against an insecure backend.
- All secrets come from the host environment (`POSTGRES_PASSWORD`,
  `MINIO_ROOT_USER/PASSWORD`, `VAULT_TOKEN`, `ADMIN_API_CLIENT_SECRET`,
  `ACME_EMAIL`, `PUBLIC_BASE_URL`) — no dev defaults baked in. Services run in the
  `Production` environment with `Auth:RequireHttpsMetadata=true`.

Postgres RLS (ADR 0005) is enabled in every profile as defense-in-depth.

### The edge is the only ingress

There is no second proxy to fall back to. `EDGE_TLS_ENABLED=false` is the one lever,
and it does not restore service — it drops the edge to plain HTTP on `:80`, which is
useful for diagnosing a TLS problem and nothing else. The recovery path for a bad
ingress is a fix pushed to `master`, so treat a change to the route table or the
certificate code as the highest-risk change in the repository.

The one thing no lever undoes is HSTS: leave `EDGE_HSTS_MAX_AGE` at 0 unless you mean
it, because a browser that has seen the header refuses plain HTTP for the full max-age
no matter what is answering.

**Checking the edge is actually serving.** The Host header is the whole of what the
route table matches, so check with it explicitly:

```sh
curl -si -H 'Host: admin.highgeek.eu'    http://127.0.0.1/api/admin/domains
curl -si -H 'Host: platform.highgeek.eu' http://127.0.0.1/api/platform/observability
openssl s_client -servername admin.highgeek.eu -connect 127.0.0.1:443 </dev/null 2>/dev/null \
  | openssl x509 -noout -issuer -serial -dates
curl -si -H 'Host: auth.highgeek.eu' http://127.0.0.1/.well-known/openid-configuration
```

The last one is worth running on every deploy that touches hosts: if the issuer is
unreachable, the platform is not degraded — nobody can sign in to anything.

`scripts/obs-smoke.sh` additionally asserts `dcms_edge_certificates` has series, which is
how the renewal sweep having stopped is found before the certificates expire rather than
after. `docker compose logs edge` reports every sweep, including one that renewed nothing.

**Where certificates come from.** Every one of them is issued by the edge. The renewal
sweep (`CertificateRenewalService`) runs at startup and then hourly, and it does two
things per pass: renew what is inside the 30-day window, and **issue what is missing** —
every hostname on the allow-list (`GET /internal/tls-hostnames` on site-host, plus the
platform's own `admin.` / `platform.` / `auth.` / `grafana.` / `git.`) that has no row in
`edge.certificates`. That backfill is what makes an empty store a self-correcting state.

It matters because on-demand issuance inside a TLS handshake is bounded by
`OnDemandTimeoutSeconds` and a full ACME order usually takes longer: a hostname that is
only ever attempted on demand fails the first visit, records a failure, backs off, and
fails the next one further away. A browser shows `ERR_CONNECTION_CLOSED` and nothing
recovers it. The `Missing` stat on the *Storage, edge and Vault* dashboard is the panel
that says so; it should read 0, and anything above 0 after two sweeps is an outage.

**"Missing" counts hostnames that cannot serve TLS, not rows.** A hostname that has only ever
failed still has a row — `RecordFailureAsync` writes one carrying the error and the failure
count, with no key. Counting those as held is how a completely dark platform once reported
"3 missing" while nine hostnames were refusing every handshake.

**A failure that never reached the CA does not extend the backoff.** The doubling backoff
exists to stop one tenant's deleted DNS record from spending the account's weekly budget. It
applies only to the CA actually refusing. A failure raised before the CA was ever asked
(`CertificateIssuanceUnavailableException` — Vault down, the account key undecryptable) and a
certificate that was issued and then could not be stored are both logged loudly and left
immediately retryable, because otherwise repairing our own outage is followed by hours of the
sweep skipping the hostnames it just became able to fix. Anything deferred by a backoff is
named in the sweep's log line, and the sweep clears the record on any hostname that is serving
a good certificate and is not due — so the `Failing` panel reads the present, not the last
incident.

**A hostname that serves and then stops, with no deploy in between, is the Vault token.** The
edge authenticates with an AppRole and the token it gets lives one hour (`token_ttl=1h`,
`token_max_ttl=4h` — `infra/vault/apply.sh`). VaultSharp logs in once, lazily, and caches that
token for the life of the client, which is the life of the process; nothing renewed it, so an
hour after every deploy every Transit call answered
`403 permission denied / invalid token`. The certificates already in the edge's memory cache
kept serving — entries live until the certificate expires — so the platform hostnames looked
fine while every hostname loaded later, which is every tenant site, aborted its handshake.
`VaultTokenRefresh` now re-authenticates and retries once on a 403, so this heals itself; the
warning it logs (`Vault rejected this service's token`) is the trace it left. If you see that
warning on *every* call rather than once an hour, it is the policy, not the token.

Two things have to be in place for the sweep to issue anything, and both fail loudly in
`docker compose logs edge` (`EdgeTlsPreflight` checks them 5s after start):

1. **Vault Transit.** Private keys are encrypted with the `dcms-tls-keys` key, so no
   certificate can be stored without it. That needs `infra/vault/apply.sh` to have been
   run and `VAULT_ROLE_ID_EDGE` / `VAULT_SECRET_ID_EDGE` in `.env`.
   `infra/vault/apply.sh` now does both — it creates the policies and roles and then issues
   this host whatever credentials it is missing, keeping the ones it already has.

   **This is what took the platform down.** Three things had to line up, and they did:
   `apply.sh` gained `edge` while `provision-host.sh` kept its own copy of the service list
   and did not; issuing the credentials was a sentence printed at the end of a successful
   run rather than something the script did; and nothing checked. So the role, the policy and
   the `dcms-tls-keys` transit key all existed for a service that had no credential, could
   neither store nor read a private key, and refused every TLS handshake on every hostname.

   All three are closed: one list (`infra/vault/services.sh`), `apply.sh` provisions rather
   than prints, and `scripts/deploy.sh` warns before the roll when a service declares
   `VAULT_ROLE_ID` with nothing in it. That last one is a **warning**, deliberately — making
   it fatal blocked every deploy on the host, including the one carrying the fix.
2. **DNS.** Let's Encrypt validates over HTTP-01, so each hostname must already resolve
   to this host.

Pace matters on a cold start: Let's Encrypt allows ~50 certificates per registered
domain per week. The sweep orders serially under an advisory lock for exactly that
reason, and a failed authorization counts against the same budget as a successful one.

#### Wildcards: the platform's own domains

The 50-per-registered-domain limit above is the reason this exists. Every hostname the
platform serves is under `highgeek.eu`, so per-hostname issuance capped the whole platform
at ~50 new tenant sites a week and then failed for everyone. One certificate covering
`highgeek.eu`, `*.highgeek.eu` and `*.dcms.highgeek.eu` serves all of them — three
identifiers and not two, because a wildcard matches exactly one label and so covers neither
the apex nor `x.dcms.highgeek.eu`.

These live in `edge.managed_certificates`, seeded from
`Edge__Certificates__ManagedIdentifiers` on first start and **editable by a superadmin at
platform.highgeek.eu → Certificates** afterwards, which also shows issuer, expiry, the CA's
own error and the attempt history. A tenant's own domain is unaffected: it is still issued
per-hostname over HTTP-01, or uploaded, and nothing here renews or replaces it.

**Wildcards are DNS-01 only** — Let's Encrypt refuses every other challenge type for one.
So the edge needs `Edge__Dns__Cloudflare__ApiToken` in Vault at `secret/dcms/edge`
(`Zone:DNS:Edit` + `Zone:Zone:Read`). Without it the wildcard is not issued and no rate
limit is spent — the zone is checked before an order is placed, so the CA is never asked.
The console says so on the row, in amber rather than red: **"Not attempted — nothing was
sent to the certificate authority"**, with the reason under it. That is a different fault
from a red "Last attempt failed", which is the CA refusing and is usually a DNS record.
Amber means look at this platform's configuration; red means look at the zone.

**The platform console has a bell**, top right, visible to superadmins. Every certificate
outcome lands there within two minutes — issued, refused, not attempted, expiring, expired —
and the badge does **not** clear when you open it: only opening an item, dismissing it, or
"Mark all read" clears it, and each operator has their own read state. So an unread count
sitting there means nobody has looked at the thing yet, not that nobody has glanced at the
bell. `/notifications` in the console shows the full list. See
`docs/adr/0012-platform-notifications.md`.

**"Renew now" records the request on the certificate, not on the issued artifact.** The row
shows *Reissue pending* until the CA answers — issued or refused — and then clears. A request
made while the Cloudflare token is missing deliberately **stays** pending: nothing was spent,
so there is nothing to protect, and the press is honoured on the first sweep after the token
is written rather than being silently dropped. A badge that will not clear therefore means
"still cannot order", and the reason is on the row.

**The rate limit that matters is no longer the 50.** It is the **duplicate-certificate
limit: 5 per identical set of identifiers per 7 days**, which renewals are *not* exempt
from. One certificate covering the platform means five bad issuances take TLS off every
hostname at once, for a week, with no way to hurry it. So managed certificates carry a
ceiling of their own in `edge.managed_certificate_attempts` — 3 issuances per 7 days, and
3 CA refusals per hour — and **a restart does not clear it**, unlike the per-hostname
backoff, which `EdgeTlsPreflight` deliberately does clear. If the console says "0 of 3
remaining", something has been re-ordering in a loop; find that before raising the ceiling.

Cutover is deliberately gradual: the handshake prefers an **exact** hostname match and only
falls back to a wildcard, so per-host certificates keep serving until they expire and the
wildcard carries the names that have no row. That also means a tenant's uploaded certificate
always wins over the platform wildcard, which is the behaviour you want if they have gone to
the trouble of uploading one.

```sh
# The same certificate should answer for a name under each SAN.
for h in admin.highgeek.eu highgeek.eu 0902b3e9995644f98e0ac35bc74b39d5.dcms.highgeek.eu; do
  echo -n "$h "
  openssl s_client -servername "$h" -connect 127.0.0.1:443 </dev/null 2>/dev/null \
    | openssl x509 -noout -serial
done
```

### Single sign-on into Grafana and Forgejo

The edge signs an operator in once (cookie + OIDC against identity, client `dcms-edge`) and
tells each console who they are in the header dialect it reads — Grafana's `[auth.proxy]` and
Forgejo's reverse-proxy authentication, both `X-WEBAUTH-USER`. Neither runs its own OIDC.

It is **all or nothing on one variable**: `EDGE_OIDC_CLIENT_SECRET`. Identity seeds the
`dcms-edge` client from it and the edge authenticates with it, so the two must hold the same
value and roll together. `infra/vault/apply.sh` generates one when it is missing and never
overwrites an existing one.

**Empty means single sign-on is off**, fail-open: no route carries a policy, no header is
asserted, and both consoles fall back to their own sign-in. That is the right trade — this is
the public ingress, and refusing to serve tenant sites over an operator credential would be the
wrong way to fail — but it is nearly invisible, which is how it survived a deployment
unnoticed. Two things now make it visible: the edge logs `SINGLE SIGN-ON IS OFF` at startup,
and the secret is generated rather than waited for.

**Grafana hides the failure; Forgejo exposes it.** Grafana falls back to its own login form, so
"SSO is off" and "SSO worked and then asked me to sign in" look identical. Forgejo's fallback
is a password form, and a user mirrored from DCMS by `ForgejoUserSync` may have no Forgejo
password at all — so for them it is a page that cannot be passed, and the platform reads as
broken rather than unconfigured. If Forgejo asks for a password, check
`docker compose logs edge | grep 'SINGLE SIGN-ON'` before anything else.

What has to be true for Forgejo SSO, all of it already in the compose files:

| Setting | Value | Why |
|---|---|---|
| `service.ENABLE_REVERSE_PROXY_AUTHENTICATION` | `true` | Turns it on for the web UI. |
| `service.ENABLE_REVERSE_PROXY_AUTHENTICATION_API` | `false` | The API authenticates with tokens; enabling this would make the reverse proxy responsible for CSRF. |
| `service.ENABLE_REVERSE_PROXY_AUTO_REGISTRATION` | `false` | The edge must never invent a username — see below. |
| `security.REVERSE_PROXY_AUTHENTICATION_USER` | `X-WEBAUTH-USER` | The header the edge asserts. |
| `security.REVERSE_PROXY_TRUSTED_PROXIES` | `172.16.0.0/12` | The compose network. Forgejo publishes no host port, so nothing else can reach it. |

**The username is a claim, not a derivation.** `ForgejoUserSync` allocates names from the
email's local part with a `-2` suffix on collision, so two people at `jmartin@` different
domains become `jmartin` and `jmartin-2`. Identity emits the allocated name as a
`forgejo_username` claim and the edge asserts only that. An edge that recomputed it would, on
any collision, sign one user in as another in the server holding every tenant's repositories.
No claim means no header — Forgejo's own sign-in is the correct answer for a user the mirror
has not reached, and auto-registration is off so a guessed name cannot collide with the one the
sync will allocate.

**Git over HTTPS is deliberately untouched.** `/{owner}/{repo}/info/refs`, `git-upload-pack`,
`git-receive-pack`, `git-upload-archive` and LFS are separate routes at a lower `Order`, with no
policy and no header. Those requests carry the per-user Basic credential the sync provisioned;
asserting a browser session on top would not add a check, it would replace one — a push
attributed to whoever is signed in in that browser. `IdentityHeaders.Resolve` refuses a second
time whenever an `Authorization` header is present, so a missed URL shape still fails safe.

**Signing out of Forgejo does not sign you out.** The edge asserts the header on the next
request and Forgejo signs you straight back in. Ending the session means the edge's
`/.edge/signout`, not Forgejo's.

### Rate limiting, caching and scaling out

**Rate limiting** runs at the edge as well as in each service, and the two are not
duplicates. A service partitions on `RemoteIpAddress`, which behind a proxy is what
`UseForwardedHeaders` reconstructed from a chain the edge assembled — and each replica
counts separately, so three content-api replicas admit three times the configured
limit. At the edge the address is the actual TCP peer, one process counts, and a
refused request costs no downstream work. `EDGE_RATE_LIMIT` is the generous ceiling
(a tenant page pulls dozens of assets); `EDGE_AUTH_RATE_LIMIT` covers the sign-in
surface only, where the attack is cheap and the prize is an account. The ACME
challenge, `/health` and WebSocket upgrades are exempt — throttling any of those
causes the failure the limiter exists to prevent.

**Output caching** (`EDGE_CACHE_ENABLED`) is off. Measure it with `loadtest/` before
and after rather than assuming: a cache in front of every tenant's site is a way to
be confidently wrong in public. It never caches `/api`, `/hub`, a request carrying a
cookie, or a response setting one, and it varies by `Host` — that last one is the
line between a cache and serving one tenant's page to another, and it is asserted by
a test because getting it wrong is silent.

**Scaling a service out** is a comma-separated address list in `Edge__Upstreams__*`.
Health checks, `PowerOfTwoChoices` load balancing, and (for content-api) cookie
session affinity switch themselves on at the second address and stay out of the way
until then. That is deliberate: with one destination every one of them is an outage
amplifier — a health policy that marks the only destination unhealthy does not route
around anything, it makes the edge answer 503 for a service that is merely slow.
Affinity is only on content-api because SignalR's negotiate and the connection that
follows must reach the same replica; without it a WebSocket establishes and receives
nothing, which presents as "chat is broken sometimes".

### Why `/api` and `/hub` on tenant domains still go through site-host

The plan for this work assumed the edge could forward them straight to content-api,
"since the edge already resolves host → tenant for TLS". It does not: it asks
site-host `/internal/tls-allowed` whether a hostname is *allowed*, never which tenant
it belongs to, precisely so the most exposed process on the platform holds no grant
on `tenancy.domains`.

Folding `SiteHost/ApiProxy` in would therefore mean either widening that grant or
replicating the host → tenant cache at the edge. Both put the platform's most
safety-critical lookup in a second place with its own TTL and its own invalidation
path, where a stale entry is not a slow page but one tenant's data answered to
another. What it buys is one internal hop on traffic that is mostly form
submissions and chat, because the pages themselves are statically built.

So it stays where it is. The version worth building later is the opposite direction:
teach content-api to resolve a tenant from the `Host` header (falling back to
`X-Dcms-Tenant` for the operator plane), which keeps the resolution in a service that
already owns tenancy and lets the edge forward without knowing anything.

**Built 2026-10-23.** The edge now routes a tenant domain's `/api` and `/hub` straight to
content-api (`tenant-api`, `tenant-hub`), forwarding the visitor's Host and nothing else it
knows; its role still reaches the `edge` schema only. content-api resolves the Host in
`SiteHostResolution`, before Finbuckle, with **site-host's own** `DomainResolver` and its
invalidators, moved to `Dcms.Shared.Sites` so both services share one answer and one
invalidation path. A request that already names its tenant (the admin host's hub, site-host's
proxy) or arrives on an undotted internal name is left alone. The hop cost ~2 ms of CPU and two
spans per delivery request (`loadtest/findings/2026-10-23-vps1-route-cost.md`). site-host's
`ApiProxy` stays for anything that still reaches it.

## Observability

Full design in [ADR 0008](adr/0008-observability.md); deployment and
troubleshooting in
[`infra/observability/README.md`](../infra/observability/README.md). This section
is the part an operator needs in the middle of an incident.

Grafana is at **https://grafana.highgeek.eu**, **platform SuperAdmin only**. There
is no host port; it is reachable only through the edge.

Grafana no longer speaks OIDC. The edge authenticates against identity, refuses
anyone who is not a SuperAdmin, and passes the result as `X-WEBAUTH-USER` — so an
unauthorized request never reaches Grafana at all, and its access log staying empty
is how you verify the gate. `GF_SECURITY_ADMIN_PASSWORD` is still a break-glass
local login for the case where identity, or the edge, is what is down: the login
form is only reachable when no header arrives, which is exactly that case.

The same arrangement signs operators into **Forgejo**'s web UI, gated on being a
DCMS user rather than a SuperAdmin — Forgejo does its own per-repository
authorization once it knows who is asking.

**Git over HTTPS is deliberately untouched.** `/{owner}/{repo}/info/refs`,
`git-upload-pack`, `git-receive-pack`, LFS and `/api/v1/*` are separate edge routes
with no policy and no header: those requests carry the per-user credential
`ForgejoUserSync` provisions, and asserting a browser session on top of one does not
add a check, it replaces one — a push attributed to whoever is signed in in that
browser. The header injection also refuses outright on any request that already
carries an `Authorization` header, because getting that path list wrong is the
expensive direction.

Two failure modes worth knowing:

- **`EDGE_OIDC_CLIENT_SECRET` unset** → the edge disables its own authentication,
  no route carries a policy, and both consoles fall back to their own sign-in. That
  is the safe direction: this is the public ingress, and refusing to serve tenant
  sites over a missing operator credential would be the wrong trade. `docker compose
  logs edge` says which state it is in at startup.
- **A user with no Forgejo account** reaches Forgejo's own sign-in rather than being
  auto-registered. Forgejo usernames are allocated by the sync with a numeric suffix
  on collision (`jmartin`, `jmartin-2`), so a name the edge invented could claim one
  the sync is about to hand somebody else.

### Every dashboard is blank, and so is the platform console's Signals panel

Almost always one cause: **Alloy is not running, whatever `docker ps` says.** Every
`dcms_*` metric, every exporter and every container metric reaches Prometheus through
Alloy's remote write. Prometheus scrapes only four targets directly (itself, Grafana,
Loki, Tempo), so when Alloy is down the TSDB keeps filling with *its own* metrics and
looks alive while carrying nothing anyone charted.

Check for a crash loop rather than for "running":

```sh
docker inspect -f '{{.RestartCount}} {{.State.StartedAt}}' dcms-alloy-1
docker events --filter container=dcms-alloy-1 --format '{{.Action}} {{.Actor.Attributes.exitCode}}'
```

A container that has restarted many times and is only seconds old is looping, and it
is `running` every time you look. `oom` events with `exitCode 137` mean the cgroup
limit, not the host. `./scripts/obs-smoke.sh` now fails on exactly this shape.

**If it is being OOM-killed, do not start by raising `mem_limit`.** On 2026-09-08
Alloy was killed at 22 seconds old, 44 times in a row, at its 512m limit — and it
wanted 1.4 GB, because its remote-write WAL had grown to 14 547 segments and Alloy
replays the whole thing at start-up. The spiral is self-sealing: the WAL is truncated
on a timer, and the process never lived long enough to reach it. Clearing the WAL put
Alloy back to 355 MiB at the same 512m limit.

Recovery, when the WAL is the problem:

```sh
docker stop dcms-alloy-1
docker run --rm -v dcms_alloy-data:/data busybox:1.36 \
    sh -c 'rm -rf /data/prometheus.remote_write.default'
docker start dcms-alloy-1
```

That discards the unsent backlog, which is the point: those samples were hours or days
old and Prometheus rejects anything far outside its ingestion window, so they were
never going to be delivered. `config.alloy` now bounds the WAL to an hour
(`max_keepalive_time`) and truncates every 15 minutes, so it cannot grow to that size
again — but the recovery above is still what to do if you find a large one.

Verify it took, from inside the Prometheus container:

```sh
docker exec dcms-prometheus-1 wget -qO- \
    'http://localhost:9090/api/v1/query?query=count({__name__=~"dcms_.*"})'
docker exec dcms-prometheus-1 wget -qO- 'http://localhost:9090/api/v1/query?query=count(up)'
```

Healthy is a non-zero `dcms_*` count and roughly two dozen targets, not four.

## Platform console (platform.highgeek.eu)

The operations console for platform superadmins. Backed by **platform-api**, which owns
platform authorization and observability and nothing else: users are reached over HTTP from
identity, tenants from admin-api, each behind the service that owns the schema.

### What a deploy needs in `.env`

**No secret for this console lives in `.env`.** Everything sensitive is in Vault and is
generated, not chosen:

```sh
PATH="$(pwd)/infra/vault/bin:$PATH" VAULT_ADDR=http://127.0.0.1:8200 VAULT_TOKEN=<admin> \
  infra/vault/apply.sh --seed     # generates what is absent, never overwrites
```

| Vault path | Key | Read by |
|---|---|---|
| `secret/dcms/platform-api` | `ConnectionStrings__Postgres` | platform-api, to connect |
| `secret/dcms/admin-api` | `Platform__DbPassword` | the migrate job, to `ALTER` the role |
| `secret/dcms/platform-api` | `Observability__LogJanitorSecret` | platform-api, to call the janitor |
| `secret/dcms/log-janitor` | `LOG_JANITOR_SECRET` | the janitor, to check the caller |

The two pairs must agree; `--seed` writes each pair together so they cannot disagree at
creation, and `--check` asserts all four before a deploy rolls anything. Rotating the DB
password is: change both halves, re-run the `migrate` job, restart platform-api.

What stays in `.env` is what is **not** a secret, and what the infrastructure containers —
which cannot read Vault —
needs to build a site address:

| Variable | Effect if unset |
|---|---|
| `PLATFORM_HOST` | The edge falls back to `platform.highgeek.eu`; ACME fails until a DNS A record points here. Warned by `deploy.sh`. |
| `PLATFORM_ORIGIN` | Optional. Narrows which origins may frame Grafana; defaults to the platform host plus the localhost dev origins. |
| `LOG_JANITOR_URL` | Container-log truncation stays off, and the console says so. This is the intended default. |

Everything else is automatic: `postgres-bootstrap` creates the role **without a password** (it
runs in a bare postgres image that cannot reach Vault), the `migrate` job sets that password
from Vault and creates the `platform` schema, and `identity-migrate` seeds the
`dcms-platform-spa` OIDC client.

### First deploy to a host: Vault must be provisioned, and the deploy says so

platform-api reads its whole database credential from Vault, so a host with no AppRole for it
has no credential at all — and it **refuses to start** rather than coming up and failing at the
first query. The message names the three commands. Run them once per host:

Three commands on the host, with an admin token supplied for the run and stored nowhere:

```sh
cd ~/baas-dcms
export VAULT_ADDR=http://127.0.0.1:8200
export PATH="$(pwd)/infra/vault/bin:$PATH"
export VAULT_TOKEN=<admin token>

infra/vault/apply.sh                                    # policies + AppRoles
infra/vault/apply.sh --seed                             # generate the machine-only secrets
infra/vault/provision-host.sh platform-api log-janitor  # issue this host its ids into .env

unset VAULT_TOKEN
```

`provision-host.sh` reads each role_id, mints a secret_id and writes both into `.env` — the
part that used to be four manual steps per service ending in a secret through a clipboard. It
is idempotent (a service with both ids set is left alone; `--rotate` replaces them), it
validates the token before touching anything, and it never prints or stores a secret value.
`--all` covers every service, which is what a brand-new host wants.

`PLATFORM_HOST` still belongs in `.env` by hand: it is not a secret, and the edge needs it to
build a site address.

Until then the deploy rolls everything else and fails its health gate on platform-api, with the
instruction in that container's logs. That is deliberate: a green deploy that shipped a service
which cannot reach its database is worse than a red one that says which command is missing.

### Writing a secret value into Vault by hand, and the stdin trap

Most secrets are generated by `apply.sh --seed`. The ones that come from outside the platform
— an SMTP password, the edge's Cloudflare API token — have to be written by a person, and the
obvious way to do that has a trap that writes an **empty value and reports success**.

`infra/vault/bin/vault` is not the Vault binary. It is a wrapper that runs
`docker exec -i dcms-vault-1 vault`, because no host installs the CLI. The `-i` is what lets
`apply.sh` pipe policies in on stdin — and it means **every** `vault` call in a pipeline
attaches to that stdin and can consume it. So this, which looks careful, does not work:

```sh
# WRONG. The AppRole login eats the payload; the put writes "".
printf '{"Key":"value"}' | ssh vps1 '
  export VAULT_TOKEN=$( . ~/.dcms/vault-ops.env; vault write -field=token auth/approle/login \
      role_id="$VAULT_OPS_ROLE_ID" secret_id="$VAULT_OPS_SECRET_ID" )
  vault kv put -mount=secret dcms/edge -'
```

The login runs first, through the same `docker exec -i`, and drains the JSON meant for the
`put`. Vault then stores a new version containing an empty string. Give every *other* vault
call its own empty stdin:

```sh
printf '{"Edge__Dns__Cloudflare__ApiToken":"%s"}' "$TOKEN" | ssh vps1 '
  cd ~/baas-dcms
  export VAULT_ADDR=http://127.0.0.1:8200
  export PATH="$PWD/infra/vault/bin:$PATH"
  export VAULT_TOKEN=$( . ~/.dcms/vault-ops.env; vault write -field=token auth/approle/login \
      role_id="$VAULT_OPS_ROLE_ID" secret_id="$VAULT_OPS_SECRET_ID" </dev/null )
  vault kv put -mount=secret dcms/edge -'
```

JSON on stdin rather than `Key=value` on the command line keeps the secret out of `ps` and out
of shell history. A full `put` replaces the whole secret, so read the path first and include
every key it already holds — or use `kv patch`, which merges, with the same `</dev/null`.

**Always read it back.** An empty write is worse than no write: `AddDcmsVault` loads Vault
*last*, so an empty value in Vault silently overrides a correct one in the environment. A
length check is enough to catch every failure this section describes.

```sh
vault kv get -format=json secret/dcms/edge </dev/null \
  | python3 -c 'import json,sys; v=json.load(sys.stdin)["data"]["data"]["Edge__Dns__Cloudflare__ApiToken"]; print(len(v), repr(v[:5]))'
```

This is not hypothetical. On 2026-09-07 two consecutive writes of the Cloudflare token stored
an empty string this way, and the version before them held a value that had been pasted wrong
in a way no amount of care at the keyboard would have caught: **93 characters**, a well-formed
53-character `cfat_` token with a well-formed 40-character classic token concatenated onto the
end of it. Cloudflare rejected the *header format* — `6003 / 6111 Invalid format for
Authorization header` — before ever authenticating, which reads like a code fault rather than
a bad paste. Neither half authenticated when split, so it was two dead credentials, not one
live one badly stored.

Cloudflare's own formats are the useful check: an API token is either **53 characters**
(`cfat_`/`cfut_` prefix) or **40** (the classic form). Any other length is a paste error.

```sh
read -rs -p 'token: ' T; echo
case ${#T} in 40|53) ;; *) echo "length ${#T} — not a Cloudflare token; not writing" ;; esac
```

`PLATFORM_HOST` has a second reader, and forgetting that cost a sign-in outage.
`identity-migrate` -- not `identity` -- is the job that runs `IdentitySeeder`, and the seeder
registers the console's OIDC redirect URI as `https://$PLATFORM_HOST/auth/callback`. Config set
only on the `identity` service reaches the seeder never, so the client was registered against
`localhost` and OpenIddict refused every sign-in with *"The specified 'redirect_uri' is not
valid for this client application"*. Both services now merge one `x-vps-identity-seed` anchor,
and the seeder **converges** the two SPA clients' redirect URIs onto configuration instead of
only creating them -- so changing `PLATFORM_HOST` or `PUBLIC_BASE_URL` and redeploying repairs
a mis-registered client, and `identity-migrate`'s log names the old and new URIs when it does.
The Grafana client is still create-once: changing `GRAFANA_DOMAIN` means deleting that row
before the next deploy re-seeds it.

### Least privilege, and what it means when something breaks

platform-api connects as `dcms_platform`: `USAGE` on `obs`, read/write on
`platform.role_permissions`, and **no grant on any other schema**. Two consequences worth
knowing before debugging it:

- **It cannot write audit rows.** Records ride JetStream (`AddDcmsAuditOverNats`) and admin-api's
  writer appends them. If audit rows from the console are missing, look at NATS, not Postgres.
- **It cannot delete audit data**, and that is not a setting. There is no grant to remove.

### The console is empty or refuses everyone

- **A blank console for a real operator** — they hold no platform permission. `SuperAdmin`
  bypasses the check entirely; anyone else needs rows in `platform.role_permissions`. The
  Access page edits them, and a change takes effect within the 5-minute `pperm:` cache.
- **Storage page shows no stores** — it distinguishes the two causes. "No store sizes reported
  yet" means Prometheus answered and the `store-usage` sidecar has not; "not answering" means
  Prometheus is down.
- **Monitoring shows a blank frame** — Grafana refused to be framed. Check
  `GF_SECURITY_ALLOW_EMBEDDING` and that `frame-ancestors` names this host. Note the cookie
  works only because the console and Grafana share the registrable domain; moving the console
  to a different domain breaks it silently.

### Purging logs

Loki is the only real delete primitive. Selectors are narrowed server-side with
`category!="audit", category!="security"` and the effective selector is returned — audit and
security streams are held 90 days as an integrity control and aiming at them is refused.
Deletes apply after Loki's 2-hour delay and can be cancelled until then, from the same page.

Prometheus needs `--web.enable-admin-api` (set, with the exposure noted in `docker-compose.yml`);
Tempo has no delete API at all. Container-log truncation needs the `logjanitor` compose profile,
which is off by default because that sidecar holds write access to Docker's container directory.

### Somebody reports a trace id

This is the workflow the whole effort exists for. Every response carries
`X-Dcms-Trace-Id`; every failed request in the admin SPA shows it behind a copy
button; every browser-facing 5xx renders it on the error page; every RFC 9457
body carries it as `traceId`.

1. Open **Ops → Trace lookup** and paste the id.
2. Three panels resolve from that one string: the **Tempo trace** (the span tree,
   across every service and every NATS hop), the **Loki lines** tagged with it,
   and the matching **`audit.audit_events` rows**. The audit table has stored
   `TraceId` since ADR 0007, which is why the join works at all.
3. If the trace panel is empty but the others are not, the id is **older than 7
   days** — Tempo's retention. The audit row (400 days) and the log lines (30
   days; 90 for audit and security streams) are still there. That is a
   limitation, not a fault; say so to the reporter rather than hunting for a bug.

An `X-Dcms-Request-Id` works too, though it resolves to the audit rows and logs
rather than to a span tree.

### Retention at a glance

| Store | Kept | Cap |
|---|---|---|
| Prometheus (metrics) | 30 d | 8 GB |
| Loki (logs) | 30 d — **90 d** for audit/security streams | ~8 GB |
| Tempo (traces) | **7 d** | ~4 GB |
| `audit.audit_events` | 400 d, by partition | — |
| Docker json logs | 3 × 50 MB per container | ~3 GB |

Check the budget with `du -sh ~/dcms-data/{prometheus,loki,tempo,grafana}` on
vps1. The **Ops → Retention and disk** dashboard tracks the same numbers with a
fill-rate projection, and the host disk alert fires below 20 % free.

### The audit metrics now actually export

The six `Dcms.Audit` metrics in the table above were documented for a release
while exporting nothing: `AddMeter` was never called, and the OTel SDK silently
drops instruments from an unsubscribed meter. Because the headline guidance is
that `dcms.audit.recorded` **flat-lining** is the alarm, an unsubscribed meter and
a compromised platform produced identical graphs.

They are now subscribed via `DcmsMeters.All`, laid out on **Audit & security →
Audit health** against exactly the alert table above, and guarded by
`DcmsMeterRegistrationTests`, which fails the build if a meter defined in the
solution is not subscribed. If you add a meter, add it to `DcmsMeters`.

### Alerts

Rules live in `infra/observability/prometheus/rules/alerts.yml` (23 rules across
audit, availability, resources, infrastructure and security). They route through
a Grafana webhook to `POST /api/internal/alerts` on admin-api, which enqueues
onto the **`EMAIL` work queue** that email-worker already owns — so relay
credentials stay in exactly one container.

The webhook authenticates with a bearer token (`ALERT_WEBHOOK_SECRET`) compared
in constant time. Grafana's webhook contact point cannot sign a body, so this is
weaker than an HMAC and is treated accordingly: admin-api **refuses to start in
Production** on a secret shorter than 16 characters or drawn from a weak set, the
endpoint fails closed when no secret is set, and every accepted call is audited
as `observability.alert.notified`.

### Deployment gotchas that have already bitten

- **A config change had no effect.** Alloy's config is a bind-mounted *file*;
  a plain restart reads the old inode. `up -d --force-recreate <service>`.
- **A store restart-loops on `permission denied`.** Its data directory is owned by a
  different uid than the process. These are named volumes with `o: bind`, which Docker
  populates from the image — ownership included — so the image's own uid is the right one.
  Do not pin `user:` on them. Full explanation in `infra/observability/README.md`.

### Is the telemetry budget being kept?

```sh
./scripts/obs-disk-check.sh        # on vps1, from ~/baas-dcms
```

Prints each store's peak size, growth trend, projected size at the end of its retention
window, and its budget. Exit status is the number of stores projected over. The same series
drive three alerts, so this is the readable view rather than the control — there is nothing to
remember to run.

Projections are marked provisional until a day of history exists: a store's initial fill from
empty to steady state, extrapolated across thirty days, is a scare rather than a projection.

### When the dashboards themselves are the problem

- **A whole service missing from every panel** — `OTEL_EXPORTER_OTLP_ENDPOINT` is
  unset on it. The wiring is gated on that variable and silent without it.
- **Everything green but users cannot reach the site** — look at the `public-*` blackbox
  probes, not the per-service ones. The internal probes only prove a service answers on the
  compose network, which stays true when DNS, the edge or a certificate is the problem.
- **Everything missing at once** — check `alloy`. Its UI (port 12345, not
  published; tunnel to it) shows every pipeline component's state and is the
  fastest way to see what stopped.
- **Grafana up, Postgres panels erroring** — the `dcms_grafana` role or the
  `obs.*` views are missing. The role is manual on an existing cluster
  (`infra/observability/README.md`, step 5); the views are applied by admin-api
  on start.
- **A Grafana login refused** — `role_attribute_strict` is working. The user is
  not a SuperAdmin, and a Grafana Viewer here could read every tenant's usage and
  every audit action on the platform.

### What is deliberately not covered

- **Direct-SQL writes.** Every service connects to Postgres as a cluster
  superuser, so a change made outside the application produces no audit row and
  no span. CDC is the control that would see it; it is designed and deferred
  (ADR 0008), with a reserved metric name and an empty panel on the security
  dashboard.
- **Automated Postgres backups.** vps1 has none. The retention dashboard and disk
  alert make the absence visible; they do not fix it.
