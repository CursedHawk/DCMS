# Architecture Decision Records

One file per decision, numbered. The major architectural decisions made during
planning (Postgres FTS for search, SignalR + Redis for chat, DB-polling for
scheduled publishing, shared-table tenancy + RLS, bucket-per-concern MinIO
layout, media proxy-streaming, Mode B build sandboxing, no .NET Aspire, JWTs
without permission claims) are recorded in the project plan and get an ADR here
as their implementation phase lands.

- [0001](0001-imagesharp-pinned-to-3x.md) — ImageSharp pinned to 3.x (superseded by 0039)
- [0002](0002-awesomeassertions-over-fluentassertions.md) — AwesomeAssertions over FluentAssertions
- [0003](0003-tenancy-owned-by-admin-api.md) — Tenancy & authorization data owned by admin-api
- [0004](0004-live-chat-signalr-redis.md) — Live chat via SignalR + Redis backplane in content-api
- [0005](0005-rls-defense-in-depth.md) — Postgres RLS as a defense-in-depth backstop
- [0006](0006-mode-a-html-css-in-git.md) — Mode A sites are HTML/CSS files in git, edited with GrapesJS
- [0007](0007-audit-logging.md) — Platform-wide audit logging: transactional outbox + HMAC hash chain
- [0008](0008-observability.md) — Observability: OpenTelemetry into a single-host LGTM stack
- [0009](0009-in-app-notifications.md) — In-app notifications: admin-api hub, fan-out on write
- [0010](0010-yarp-edge.md) — The public edge is a .NET service (`Dcms.Edge`), not Caddy
- [0011](0011-wildcard-tls-dns01.md) — DCMS-managed wildcard certificates over DNS-01
- [0012](0012-platform-notifications.md) — Platform notifications: addressed to a role, no fan-out
- [0013](0013-platform-console-live-updates.md) — The platform console gets a socket of its own (supersedes 0012's polling)
- [0014](0014-admin-console-bff.md) — The admin console authenticates by session cookie at the edge, not by a token in `localStorage`
- [0015](0015-forced-rls.md) — The database enforces tenant isolation, not just the ORM (supersedes 0005's deferral; implemented)
- [0016](0016-plugin-contracts.md) — Plugins own their code and meet through versioned contracts
- [0017](0017-plugin-api-ecosystem.md) — Every plugin is an API: `.Api` packages, open contracts, hooks, installed plugins
- [0018](0018-plugin-admin-pages.md) — A page per plugin instance; plugins describe data sets, the console renders them
- [0019](0019-plugin-screens.md) — Plugins ship their own admin screens and menu entries; permissions are theirs to add
- [0020](0020-mode-d-react-visual-builder.md) — Mode D: a visual builder whose output is a real React application
- [0021](0021-dynamic-apps.md) — Dynamic Apps: a tenant-defined application runtime inside the plugin boundary
- [0022](0022-user-authentication.md) — User Authentication: tenant-scoped enterprise users, signed in by Identity, enforced at the edge
- [0023](0023-google-analytics-plugin.md) — Google Analytics as a plugin: a Measurement ID per site, looked up at runtime, loaded after consent
- [0024](0024-async-jobs.md) — One ledger for background work, live progress, and one operation per idempotency key
- [0025](0025-flow-scripts.md) — Flow scripts run in a separate, credential-free Deno sandbox
- [0026](0026-environments.md) — Environments are tenants of one workspace; configuration moves between them as reviewed migrations
- [0028](0028-environments-as-a-dimension.md) — Environments are a dimension of one tenant: shared media and members, per-environment configuration and content
- [0029](0029-functions.md) — Functions: tenant-written TypeScript in a repository, a generated SDK, and host calls out of a credential-free sandbox; replaces Dynamic Apps flows
- [0030](0030-csharp-functions.md) — C# functions: Roslyn-compiled IL on .NET's WebAssembly runtime inside the same Deno sandbox, a generated C# SDK, Roslyn in the browser for the IDE
- [0031](0031-functions-packages-and-local-development.md) — Functions: external APIs through a checked broker, desktop development with the dcms CLI and device sign-in, npm and NuGet packages locked and verified
- [0032](0032-dcms-cli-and-desktop-agents.md) — The dcms command line in .NET: full workspace control from the desktop for people and their own AI agents, scoped on the server
- [0033](0033-background-agents.md) — Background agents: site agents and the assistant outlive the page, one agent per site, the assistant delegates site changes
- [0034](0034-compaction-and-knowledge.md) — Whole-conversation compaction (summary, append-only after, cache-friendly) and the AI knowledge store agents read on demand, archiving each compacted part
- [0035](0035-workspace-ai-providers-and-usage.md) — Several AI providers per workspace (picked when a conversation starts) and a daily usage ledger charted per provider
- [0036](0036-jobs-worker-service.md) — jobs-worker is its own service and image; admin-api serves admin requests only; one shared admin-plane composition
- [0037](0037-websockets-plugin.md) — WebSockets plugin: a site hub with its own backplane, channels with JSON-Schema payloads typing the site client, the Functions SDK and validation
- [0038](0038-chat-plugin.md) — Chat: a community chat plugin (channels, direct messages, threads, files, moderation) apart from Live Chat; plugin-authorized WebSockets channels
- [0039](0039-netvips-for-images.md) — libvips (NetVips) for raster images, replacing ImageSharp and its licence-gated fixes
- [0040](0040-sandbox-runner.md) — sandbox-runner alone holds the container runtime: per-build volumes filled by tar, one fixed sandbox profile, gVisor where the host has it, a backend seam for Kubernetes
- [0041](0041-function-sandboxes.md) — functions run in a gVisor sandbox per tenant environment (no network, its own socket): C# on .NET itself with warm workers, TypeScript on Deno; script-runner routes and holds the budgets
- [0042](0042-per-tenant-limits.md) — per-tenant limits: platform defaults with overrides from the platform console (AI usage, Functions, workspace size, messaging), one catalogue, read within a minute everywhere
- [0043](0043-platform-settings-and-governance.md) — platform settings and governance: one settings store read by every service, workspace lifecycle with a grace period, who may join, security policy, workspace features, announcements and maintenance mode, retention, support tools
- [0044](0044-git-configuration.md) — git is the source of truth: one code repository per site/functions app shared by all environments, one configuration repository per workspace with environments as branches, a shared working tree committed explicitly, deployments as per-item merges, variables for per-environment values
- [0045](0045-solutions.md) — solutions: a repository per solution, one owner per item, publisher prefixes, versions as tagged packages, import and upgrade as deployments, a platform catalogue; every git write is a background job
- [0046](0046-environment-lanes.md) — environment lanes: services get stages of their own, deployments stay within a lane, links pair stages across lanes; the console always shows lane, stage and which solution new items join
- [0047](0047-plugin-versions.md) — plugin versions side by side: versions declared per plugin project and released once per platform, older majors kept running per app until their support ends, then upgraded automatically or switched off with data kept
- [0048](0048-lane-repositories.md) — service lines own their repositories (`default` until environments are switched on), an explicit enable step, environment exports, and an import that checks compatibility before it writes
- [0049](0049-drag-and-drop.md) — drag and drop: one shared module on dnd-kit in `@dcms/ui` (sortable lists with keyboard and announcements, drop areas for pointer and touch), never the only way to move something
- [0050](0050-dynamic-apps-diagram.md) — a Dynamic App's data model as a diagram: React Flow in one folder, the arrangement shared and outside the configuration, undo as reversed change sets
- [0051](0051-site-packages.md) — any npm package in React sites: installs reach only the npm registries, known malware is refused, versions wait three days
- [0052](0052-angular-sites.md) — Angular sites: the framework is read from package.json, one starter, Angular in the in-browser preview and its language service in the editor; a second preview engine (Vivari) is built to compare; measured in [preview-engines.md](../preview-engines.md)
