# Load and stress testing

A harness that drives every bottleneck-bearing surface of the platform, points at an
environment by configuration, and leaves behind an evidence bundle you can read afterwards.

The platform is already well instrumented — Prometheus, Tempo, Loki, a custom
`Dcms.Platform` meter, `pg_stat_statements` — so almost nothing here is new measurement.
What was missing was *load*, a defined window to attribute it to, and one directory
holding everything that explains a number.

---

## Quick start

```sh
export DCMS_LOADTEST_USER=you@example.com DCMS_LOADTEST_PASSWORD=...   # a SuperAdmin

node loadtest/seed/provision.mjs --env vps1        # build the fixture estate
./loadtest/run.sh --env vps1 --scenario delivery --vus 10 --duration 2m
node loadtest/seed/teardown.mjs --env vps1         # remove it again
```

`run.sh` writes `loadtest/runs/<timestamp>-<scenario>-<env>/`. Neither `runs/` nor
`fixtures/` is committed.

k6 runs from the `grafana/k6` container, so there is nothing to install.

---

## Environments

One profile per environment in `env/`, selected with `--env`. Nothing in a profile is a
secret — credentials come from the environment, so profiles are shareable.

| Profile | Target | Notes |
|---|---|---|
| `local` | docker compose on your box | Correctness, not numbers: the generator shares the CPUs it is measuring. |
| `vps1` | `https://admin.highgeek.eu` (what the host's `.env` sets, not the CI label) | The measurement target. 4 cores / 7.6 GB. |

Override anything by dotted path: `--vus 25`, `--duration 3m`, or `-e thresholds.deliveryP95=200`.

### Two modes, and why both exist

- **`edge`** (default) — through `Dcms.Edge` over public HTTPS. What a real client sees, TLS and
  rate limiting included.
- **`internal`** — services addressed by compose alias, from a container on the stack's own
  network. Needs `--via <ssh-host>`.

Run the same scenario in both and difference the p95: that is what separates *the edge is
slow* from *the service is slow*. Internal mode is also the only way to load the delivery
and site planes without DNS — the edge routes `/api` on the admin host to **admin-api**, so
content delivery is reachable only through a tenant domain, and in internal mode that
domain is just a `Host` header.

---

## Scenarios

| Scenario | Drives | Auth | Safe to run with others |
|---|---|---|---|
| `delivery` | content-api reads, Redis, OpenAPI assembly, media bytes | no | yes |
| `sitehost` | site-host, MinIO, DomainResolver | no | yes |
| `admin` | admin-api list endpoints, permission cache, audit | yes | yes |
| `publish` | outbox → NATS → cache invalidation, end to end | yes | yes |
| `media` | media-worker, libvips, MinIO writes | yes | **no — run alone** |
| `sitebuild` | site-builder, build queue, all three render modes | yes | **no — run alone** |
| `ratelimit` | content-api's per-IP limiter, deliberately | no | alone |
| `mixed` | all of the above at realistic ratios | yes | — |
| `analytics` | the anonymous beacon, ANALYTICS ingest, dashboard; teardown waits for the drain | yes (dashboard) | yes |
| `routecost` | every route alone at a fixed rate: CPU-ms per request per container (below) | yes | **no — run alone** |

`media` and `sitebuild` are marked because of arithmetic, not caution: the image consumer
runs four handlers, the git build lane one by default (`DCMS_BUILD_CONCURRENCY`), and each
Mode B build sandbox is allotted `DCMS_BUILD_CPUS=2` and `DCMS_BUILD_MEM=2g`. Two concurrent
Mode B builds claim the whole host.

Note that `--build-mode all` no longer measures what it originally did. Publishes are routed
by render mode onto separate subjects and site-builder drains each on its own lane
(`site-builder-prerender`, `site-builder-git`, `site-builder-static`), so the 95x head-of-line
blocking that run first found is gone by construction. It is now a regression test for the
split: Mode A's and Mode C's p95 under `all` should stay close to their p95 alone (Mode A shared
the Mode B lane until 2026-10-22: 51 s mixed, 2 s alone).

### `sitebuild --build-mode`

The three render modes are three different programs, and one duration threshold across them
would be meaningless for any of them. Pick one:

| `--build-mode` | Pipeline | What it costs | Needs |
|---|---|---|---|
| `StaticFiles` (default) | Mode C: unzip a staged bundle into the artifact prefix | the **floor** — queue, dispatch, MinIO writes, activation, with the build itself nearly free | nothing extra |
| `StaticPrerender` | Mode A: read committed HTML/CSS from Forgejo, assemble pages in C# | floor plus a git read plus work linear in `seed.modeAPages` | Forgejo |
| `ReactApp` | Mode B: package install + `vite build` in a per-build sandbox container | minutes; the only mode that competes for host CPU | `seed.modeB=true` when seeding, **and the sandbox image on the host** |
| `all` | round-robins over whichever modes the fixtures have | contention *between* pipelines | — |

The interesting number is not any one of these. It is Mode A minus Mode C — the assembler's
real cost, with the queue and the object writes subtracted out — and Mode B minus Mode A,
which is the whole Node toolchain.

`site_publish_to_live_ms` is queue wait **plus** work; `dcms_site_build_duration_seconds` in
the bundle is the work alone. The gap between them is the wait, and that is what a VU count
above the consumer's concurrency is for.

> **Mode B needs `dcms/site-build-sandbox:latest` present on the host.** It is the one image
> no container ever references between builds, so `docker image prune -a` deletes it and
> nothing else — which is exactly how it went missing on vps1. `scripts/deploy.sh` now fails
> the deploy if the tag does not resolve.

### Signing in: through the edge, as the console does

The admin plane sits behind the edge BFF (ADR 0014). The edge **strips** any
`Authorization` a client sends on the admin host's `/api` and attaches its own, and since
BFF phase 5 `dcms-admin-spa` no longer holds `dcms.admin`. So there is no bearer token a
load generator could mint that admin-api would ever see.

`lib/mint-session.mjs` therefore signs in the way a browser does:
- `/.edge/signin`
- identity's login form (antiforgery token included)
- the `form_post` back to `/.edge/signin-oidc`
- `/.edge/me` for the CSRF token

Every admin request then carries the session cookie, `X-Dcms-Csrf` and a same-origin
`Origin` (`adminHeaders()` in `lib/k6.js`). That is exactly what the console sends, so
the edge's session lookup and token attach are now part of every admin measurement.

Two consequences:

- **No run-length limit.** The edge refreshes the tokens behind the session, serialised per
  session, so one session serves every VU for as long as the run lasts. The old eight-minute
  ceiling was the ten-minute token lifetime and is gone.
- **Admin scenarios cannot run in `internal` mode.** Skipping the edge skips the only
  component that turns a session into a bearer admin-api accepts; `run.sh` refuses it.
  `delivery`, `sitehost` and `ratelimit` need no credential and still run internally.

### The rate limiters, and exempting the generator

Two limiters stand between a load generator and the platform, both per client IP:

- **the edge**: 1200 requests per 60 s across every host it serves (`EDGE_RATE_LIMIT`,
  `src/Services/Dcms.Edge/Protection/EdgeRateLimiting.cs`);
- **content-api and site-host**: 600 per 60 s each (`RATE_LIMIT_PERMITS`,
  `AddDcmsRateLimiting`).

A load generator is one IP, so **a run above ~10 req/s measures the limiters, not the
platform**. The first run after the edge replaced Caddy found this the hard way: `delivery` at
10 VUs came back 97 % 429s, the edge rejecting ~427 req/s.

**Exempt the generator instead of raising the limits.** Platform console → Operations →
**Rate limits**, add the generator's public address (or its range) with a note. The edge matches
the connection's real address, stands aside, and tells content-api and site-host to do the same
(`X-Dcms-RateLimit-Exempt`, which the edge strips from every inbound request). It takes effect
within seconds, and nothing is lowered for anyone else. Remove it when the run is over. The
sign-in limit (30/min) still applies to an exempt address.

From a script, `seed/exempt.mjs` does the same through the same API:

```sh
node loadtest/seed/exempt.mjs --env vps1 add 51.195.116.123 "load test"
node loadtest/seed/exempt.mjs --env vps1 remove 51.195.116.123
```

Verify both states with the `ratelimit` scenario: exempt, it should see no 429s; after
removing the exemption, it must see them again:

```sh
./loadtest/run.sh --env vps1 --scenario ratelimit --vus 20 --duration 90s --via vps1
```

A DoS control relaxed for convenience and never restored is the one nobody checks again.
That scenario exists so this one cannot happen quietly.

---

## What a request costs: `routecost`

The staircases find where a surface stops scaling; at that point every request queues, so their
latencies say the host is full, not which request filled it. `routecost` runs each of ~20 routes
alone at a fixed rate well below the knee (`RC_RATE`, default 30 req/s; writes a fifth of that) for
`RC_SEG` seconds, `RC_GAP` apart, after an idle baseline of the same length. run.sh records every
container's cgroup CPU every 5 s for it (`collect/cpusample.sh`, over `--via`) and finishes with
`collect/routecost.mjs`, which writes `routecost.txt`: CPU-ms per request per container, idle
subtracted, costliest route first. `RC_ONLY=a,b` re-measures a subset after a fix.

```bash
./loadtest/run.sh --env vps1 --scenario routecost --via vps1 -E RC_RATE=40 -E RC_SEG=60 -E RC_GAP=15
```

Each route owns its window, so Tempo's traces and Pyroscope's profiles for that window are that
route's alone -- which is what turns a cost into a cause
([2026-10-23](findings/2026-10-23-vps1-route-cost.md)).

## Finding the limits: `stress.sh`

A single plateau says how a surface behaves at one load. To find where it stops, run a staircase:

```sh
./loadtest/stress.sh --env vps1 --scenario delivery --steps "10 25 50 100 200 400" --duration 2m -- --via vps1
```

One `run.sh` bundle per step, one summary line per step (req/s, error %, p95, every tagged p95,
and the generator's own load average), appended to `runs/stress-<scenario>-<env>.tsv`. It stops
at the first step past `--max-fail` (5 %) or `--max-p95` (5000 ms). Raise both to see what
happens *past* the knee: whether throughput holds or collapses is the more important answer.

**Staircases grow the fixtures.** `publish` creates posts and `media` uploads images, and
nothing deletes them, so an `admin` step late in a campaign measures bigger tenants than one
early in it. Re-seed (teardown, then provision) before a like-for-like comparison.

---

## Dynamic Apps: `seed/dynamic-apps.mjs`, the probe, and `dynamicapps`

A separate estate, one tenant (`da-stress`, NOT removed by `teardown.mjs`), built to exercise
every part of the Dynamic Apps plugin at once:

```sh
node loadtest/seed/dynamic-apps.mjs --env vps1                  # ~115k records; -e da.scale=0.1 for a small one
node loadtest/seed/dynamic-apps-probe.mjs --env vps1            # all sections, or --only functional|limits|automation|scale|model
./loadtest/stress.sh --env vps1 --scenario dynamicapps --steps "5 10 20 40" -- --via vps1
```

- **The seed** (`seed/da-model.mjs` holds the app): a Mode C site with a domain; User
  Authentication with 12 invited, activated and signed-in site users (`test+da-*@highgeek.eu`,
  one password in `fixtures/da-<env>-<tenant>.password`), groups, a bypassing and a non-bypassing
  role, a gated `/portal`; Forms; and instance `crm` with 12 tables, every field type, all three
  relationship kinds, row rules through a permission table, every public-access mode and 17
  flows covering every trigger. Data arrives through the bulk import, timed per call.
- **The probe** checks each feature (row rules per user, bypass, own records, page gating, flows
  from the site, revisions, delete behaviours, forms -> flows, cascade limit), answers every hard
  cap, runs two automation storms (one bulk update; one PATCH per record), times the expensive
  read shapes at full size, and builds instance `limits` up to the configuration ceiling.
  `--only scripts` adds a `script.run@1` table and flow to `crm` and times script storms. It writes `runs/da-probe-*.json`.
- **The scenario** mixes admin reads and writes with site-API reads as anonymous, rule-bound,
  wide and bypassing users. It has no public writes: the site API allows 120 an hour per address.

Signing in 12 site users meets the edge's 30-a-minute auth-host limit, which an exemption does
not lift; `lib/auth.mjs` waits out 429s, so the seed's user step takes about two minutes.

---

## The fixture estate

`seed/provision.mjs` builds, per tenant: a blog plugin instance, N published posts, M
uploaded images across the webp ladder's rungs, a **Mode C (StaticFiles)** site with a
provisioned domain and a succeeded build, and a **Mode A (StaticPrerender)** site in
Forgejo with a built `release` branch. A **Mode B (ReactApp)** site is added when
`seed.modeB=true`.

Four choices worth knowing:

- **Only the Mode C site gets a domain.** Every site-host and delivery measurement runs
  against it, and it is seeded by upload rather than through git so those measurements do
  not depend on the build pipeline being healthy. The git-backed sites exist to be *built*,
  which is `sitebuild`'s job, so they need no hostname.
- **The git-backed sites publish `?branch=release`.** Publishing from the default branch
  merges into release and returns no build id — the build then comes from Forgejo's push
  webhook, so a seeder taking that path would have to guess which build was its own.
  Publishing while already on release enqueues directly and returns the id to wait on.
- **Mode B's source is fetched, not written.** `GET /api/admin/sites/{id}/starter-files?template=content`
  returns the scaffold the IDE seeds a new React app with — package.json, lockfile, vite
  config, and a client generated from that tenant's own OpenAPI. Mode A's source is
  generated in `seed/sites.mjs` instead, shaped like the builder's `starterFiles()` but
  deliberately independent of it: that function lives in a TypeScript app that would have to
  be built first, and a one-page starter cannot show a cost that is linear in pages.
- **Provisioned domains.** `POST /api/admin/domains/provisioned` mints a hostname under the
  platform-owned managed zone, verified on creation. The ordinary domain endpoint issues a
  TXT challenge that `Domains:AutoVerify=false` would never let a script satisfy.
- **Generated assets.** PNGs are generated, not committed, because the media pipeline
  sniffs magic bytes and re-encodes through libvips — a renamed text blob is rejected at
  ingest and the scenario would measure the rejection path.

Both seeding and teardown are idempotent. Teardown finds tenants by slug prefix rather than
by reading `fixtures.json`, so it can clean up after a provisioning run that died before
writing one — which is precisely the run that leaves a mess. It refuses to run with a
prefix shorter than four characters.

---

## What a bundle contains

```
runs/<timestamp>-<scenario>-<env>/
  manifest.json            git sha (and whether the tree was dirty), profile, window, thresholds
  k6-summary.json          per-metric, per-tag statistics
  k6-samples.json.gz       every raw sample
  k6.log                   the run's console output
  prom/*.json              36 query_range results over exactly the run window
  traces/*.json            the slowest traces in the window, fetched whole
  profiles/<service>.json  Pyroscope CPU flamegraph per service for the window
  profiles/top.txt         per service, the functions with the most self CPU time
  logs/error-counts.json   error lines per service over the window (no line limit)
  logs/errors.json         the error lines themselves, alloy's excluded (it floods them under overload)
  pg_stat_statements.txt   top 40 statements by total execution time
  compose-ps.txt, docker-stats.txt, host.txt
```

`collect.sh` exits with the number of checks that produced nothing, and `run.sh` records it
as `collectEmptyChecks`. **Check it before trusting a bundle** — an empty `prom/` file is
indistinguishable from an idle platform, and a bundle you cannot tell apart from an idle
platform is worthless.

---

## Reading a bundle

The order matters. Each step narrows what the next one has to look at.

1. **`manifest.json`** — did the run happen? `k6ExitStatus` 99 means a threshold was
   breached (a result). Anything else non-zero means the run itself failed and the numbers
   are not a measurement. `collectEmptyChecks` > 0 means part of the evidence is missing.
   `gitDirty: true` means the code measured is not any commit.

2. **`k6-summary.json`** — *which* SLO broke, and for which tag. The scenarios tag by
   request kind precisely so this step lands on an endpoint rather than on a service.

3. **`prom/latency_p95_by_route.json`** — which route owns it. The recording rules
   aggregate by service only; this is the query that names the endpoint.

4. **`prom/saturation_*.json`** — saturation or serialization? A container at its CPU quota
   *with* `saturation_cpu_throttled` rising is starved. One at 40% CPU with
   `dotnet_threadpool_queue` growing is blocked on something. These call for opposite fixes:
   more capacity versus less blocking.

5. **`traces/*.json`** — the highest-value artifact. A latency number says an endpoint is
   slow; the span tree says which SQL statement or which MinIO call inside it owns the time.
   That is the difference between a finding and a guess.

6. **`profiles/top.txt`** — where the CPU went *inside* a process, including the parts no
   span covers: GC, serialization, a hot loop between two instrumented calls. It is self
   time per function. For the path that led there, open the service in Grafana → Explore →
   Profiles for the same window, or follow a slow trace's "Profiles for this span" link.

7. **`pg_stat_statements.txt`** — ordered by *total* time, not mean: a fast statement run a
   million times costs more than a slow one run twice.

8. **`prom/pipeline_*.json`** — a request path can look healthy while the queue behind it
   grows without bound. `pipeline_outbox_depth`, `pipeline_jetstream_pending` and
   `pipeline_*_duration` are where a worker bottleneck shows up.

Write the conclusion to `findings/<date>-<env>.md` — **committed**, unlike `runs/`, because
the bundle is reproducible and the reasoning is not. Each finding as `file:line`, the
measurement that proves it, and the fix. A finding without a number is a guess; a number
without a file is not actionable.

Findings so far: [`2026-12-22` everything, environments and git](findings/2026-12-22-vps1.md), [`2026-09-02`](findings/2026-09-02-vps1.md), [`2026-09-24`](findings/2026-09-24-vps1.md), [`2026-10-11` Dynamic Apps](findings/2026-10-11-vps1-dynamic-apps.md),
[`2026-09-26` stress/limits](findings/2026-09-26-vps1-stress.md), [`2026-10-21` full re-run + analytics + flow scripts](findings/2026-10-21-vps1.md), [`2026-10-23` cost per request](findings/2026-10-23-vps1-route-cost.md).

---

## Open hypotheses

These came out of reading the code. The harness exists to confirm or refute them, and none
should be treated as established until a bundle says so.

| # | Suspect | Where | Scenario |
|---|---|---|---|
| 1 | Hosted-site serving is uncached and buffers whole artifacts into a `byte[]`; no ETag, no 304, and a page-route miss costs up to three sequential MinIO round trips (**confirmed and fixed 2026-09-26**: `SiteArtifactCache`, 310 → 540 req/s) | `Dcms.SiteHost/SiteHostEndpoints.cs:19` | `sitehost` |
| 2 | The per-IP limiter dominates any single-source run; being in-process, its real ceiling is `PermitLimit × replicas` | `Dcms.Shared.Hosting/DcmsHostingExtensions.cs:206` | `ratelimit` |
| 3 | Domain resolution is a per-replica 5-minute memory cache whose `InvalidateAll` is a no-op | `Dcms.SiteHost/DomainResolver.cs:17` | `sitehost` |
| 4 | Media and site builds contend for the same four cores | `MediaConsumerBase.cs:32`, `SitePublishConsumer.cs:71`, `SandboxOptions.cs` | `media`, `sitebuild` |
| 5 | A publish bumps the instance generation counter, invalidating every cached list at once — a stampede onto Postgres under read load | `ContentApi/Delivery/ContentCacheInvalidator.cs` | `mixed`, `publish` |
| 6 | Publish throughput is floored by the outbox poller's interval | `AdminApi/Cms/OutboxDispatcher.cs` | `publish` |
| 7 | `GET /api/admin/content` is unpaged — it projects and serializes every row for an instance (**confirmed and fixed 2026-09-26**: unpaged, it OOM-crashed admin-api at 6,400 items; now paged, and `/page` is index-backed) | `AdminApi/Cms/ContentEndpoints.cs:29` | `admin` |
| 8 | Postgres connection saturation across 8 services × pool (**confirmed and fixed 2026-09-26**: pool caps in compose) | — | `mixed` |

---

## First run against vps1

vps1 is a live dev deployment on four cores. Ramp into it.

1. `delivery`, 10 VUs, 2 minutes, with Grafana open. Confirm the bundle is complete.
2. Raise VUs only once that is boring.
3. `sitehost` next — hypothesis 1 is the strongest and the cheapest to confirm.
4. `media` and `sitebuild` **alone**, never beside anything else on the first pass.
5. `mixed` last. It is the one that finds contention, and the one most likely to hurt.

Afterwards: `teardown.mjs` leaves no `loadtest-*` tenant behind, `scripts/obs-smoke.sh`
still passes, and `RATE_LIMIT_PERMITS` is back where it was.

## Journeys: real people, not load

`journeys/` plays people who work with DCMS, one after another, against a live environment: an owner, an editor,
a reviewer, an outsider and a site's own visitors, each signed in as themselves and mostly **not** as a super
admin, whose rights hide missing permissions. Browsers are real (Playwright). Every step says what it expects.

| Script | Story |
| --- | --- |
| `bakery.mjs` | A small business: team, site, blog, scheduled posts, forms, visitor accounts, live chat |
| `studio.mjs` | A team with development and production: approvals, deploy requests, rollback, two tabs |
| `portal.mjs` | A customer portal: site users, tickets in Dynamic Apps, Functions, WebSockets |
| `git.mjs` | A developer with their own editor: clone, push, a colleague's change, a conflict, and who may not reach the code |
| `cli.mjs` | `dcms` as ordinary members use it: browser sign-in, a refused deploy, a solution from one company to another, revoking |
| `change.mjs` | two people changing one app at once, each in a preview: a conflict, a decision, previews gone after landing |
| `video.mjs` | a video from upload to a visitor's player, odd sizes and very short clips, a broken file |
| `busy.mjs` | everybody at once for some minutes, then every post, order, chat line, sign-up and version looked for |
| `apps.mjs` | Every content app written by an editor and read by a visitor; a community chat and its moderator |
| `crawl.mjs <person> <workspace>` | Every console screen on a desktop and a 360px phone, for one person's rights |

Run from the repo root after `. ~/.config/dcms-loadtest.env`: `node loadtest/journeys/bakery.mjs`. The people and
their passwords are kept in `fixtures/journey-cast.json`, screenshots in `runs/journeys/`; git ignores both.
