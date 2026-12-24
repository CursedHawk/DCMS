#!/bin/sh
# Idempotent JetStream provisioning. Mirrors Dcms.Shared.Contracts/Messaging/Streams.cs
# — keep both in sync. Work-queue streams (MEDIA, SITES) use workqueue retention;
# event streams use limits retention with 7-day age cap.
set -e

NATS_URL="${NATS_URL:-nats://nats:4222}"

# Wait for NATS to accept connections.
for i in $(seq 1 30); do
  if nats --server "$NATS_URL" account info >/dev/null 2>&1; then
    break
  fi
  echo "waiting for nats ($i)..."
  sleep 1
done

# Subjects are CONVERGED on an existing stream; everything else about it is left alone.
#
# The distinction matters. Adding a subject is additive and safe -- nothing that was being
# delivered stops being delivered -- and it is the change this file actually sees, because
# Streams.cs grows a subject whenever a feature does. Leaving that to a human meant the
# script "provisioned" a stream that silently rejected the new subject on every cluster
# except a freshly created one, and the symptom is an event nobody receives.
#
# Retention is the opposite: work <-> limits cannot be edited in place, changing it decides
# whether a message survives being acked, and for AUDIT it is a compliance property. So a
# mismatch is reported loudly and changed by a person, not by a deploy.
converge_subjects() {
  name="$1"; desired="$2"

  if ! command -v jq >/dev/null 2>&1; then
    echo "  (jq unavailable; cannot verify $name's subject list)" >&2
    return 0
  fi

  info=$(nats --server "$NATS_URL" stream info "$name" -j 2>/dev/null) || return 0
  current=$(echo "$info" | jq -r '.config.subjects | join(",")')

  missing=""
  for s in $(echo "$desired" | tr ',' ' '); do
    case ",$current," in
      *",$s,"*) ;;
      *) missing="${missing:+$missing,}$s" ;;
    esac
  done

  if [ -n "$missing" ]; then
    echo "  adding subject(s) to $name: $missing"
    nats --server "$NATS_URL" stream edit "$name" --subjects "$current,$missing" -f
  fi
}

# Reports, never fixes. See converge_subjects for why this one is a person's decision.
check_retention() {
  name="$1"; desired="$2"

  command -v jq >/dev/null 2>&1 || return 0
  info=$(nats --server "$NATS_URL" stream info "$name" -j 2>/dev/null) || return 0
  actual=$(echo "$info" | jq -r '.config.retention')

  case "$desired" in
    work) want="workqueue" ;;
    *)    want="$desired" ;;
  esac

  if [ "$actual" != "$want" ]; then
    echo "  WARNING: $name has '$actual' retention, expected '$want'." >&2
    echo "  Retention cannot be edited in place; the stream has to be recreated," >&2
    echo "  which discards its backlog. Not something a deploy should decide." >&2
  fi
}

ensure_stream() {
  name="$1"; subjects="$2"; retention="$3"; max_age="${4:-168h}"
  if nats --server "$NATS_URL" stream info "$name" >/dev/null 2>&1; then
    echo "stream $name exists"
    converge_subjects "$name" "$subjects"
    check_retention "$name" "$retention"
  else
    nats --server "$NATS_URL" stream add "$name" \
      --subjects "$subjects" \
      --retention "$retention" \
      --storage file \
      --replicas 1 \
      --max-age "$max_age" \
      --discard old \
      --max-msgs=-1 --max-bytes=-1 --max-msg-size=-1 \
      --dupe-window 2m \
      --no-allow-rollup --no-deny-delete --no-deny-purge \
      --defaults
    echo "stream $name created"
  fi
}

# AUDIT does not fit ensure_stream's defaults, in three ways that all matter:
#
#   * retention must be "limits", never "work". A work queue removes a message once it is
#     acked and allows only one consumer per subject filter — which would forbid the extra
#     sinks (webhooks, Loki, SIEM) this stream exists to feed.
#   * the default 168h max-age would silently discard anything not drained within a week.
#   * --discard old silently trims the backlog under pressure. Audit publishers must get a
#     visible error instead, so --discard new.
#
# Note this stream is fan-out only. The system of record is the Postgres audit schema, which
# every service with database access writes transactionally; only email-worker (no database)
# and site-builder (confined to the sites schema) publish their records here.
#
# ----------------------------------------------------------------------------
# AUDIT_MAX_AGE: why this is no longer 0, and what changing it costs.
#
# This stream was created with --max-age 0, meaning never expire. Combined with
# --discard new, that is a slow trap: the stream grows without bound and, when the
# disk or a byte limit is eventually reached, it starts REFUSING new audit
# publishes. The mechanism designed to make an audit write fail loudly rather than
# vanish silently turns into the thing that makes audit writes fail.
#
# 30 days is the compromise. It is long enough that a consumer being down for a
# fortnight loses nothing — which was the original objection to a 7-day cap, and a
# fair one — and short enough that the stream cannot quietly become the largest
# thing on the host. --discard new is kept exactly as it was: under pressure a
# publisher must still see an error.
#
# What this does NOT risk: losing audit history. Postgres is the system of record
# and keeps 400 days of partitions plus permanent chain anchors. This stream is
# fan-out to sinks outside the platform, and a sink that has been offline for a
# month has a bigger problem than a gap.
#
# An existing stream with NO age limit is brought to AUDIT_MAX_AGE by the deploy. This
# used to be left to a hand-run `nats stream edit`, on the grounds that it is a policy
# decision; nobody ran it, and on 2026-10-06 the unbounded AUDIT stream (615 MB, every
# record since August) filled JetStream's store and every publish on the platform was
# refused. Only "never expire" is converged: an age somebody set deliberately is left alone.
# ----------------------------------------------------------------------------
AUDIT_MAX_AGE="${AUDIT_MAX_AGE:-720h}"

ensure_audit_stream() {
  if nats --server "$NATS_URL" stream info AUDIT >/dev/null 2>&1; then
    echo "stream AUDIT exists"
    converge_subjects AUDIT "audit.>"
    # Subjects converge; retention and discard policy do not. For AUDIT that is the whole
    # point -- they are compliance properties, and a stream created with the wrong ones has
    # to be edited by hand. check_retention reports it. See the runbook.
    check_retention AUDIT limits
    # max_age is in nanoseconds; 0 is "never expire" -- see AUDIT_MAX_AGE above.
    if command -v jq >/dev/null 2>&1 \
      && [ "$(nats --server "$NATS_URL" stream info AUDIT -j | jq -r '.config.max_age')" = "0" ]; then
      echo "  AUDIT never expires; setting max-age $AUDIT_MAX_AGE"
      nats --server "$NATS_URL" stream edit AUDIT --max-age "$AUDIT_MAX_AGE" -f
    fi
    return
  fi
  nats --server "$NATS_URL" stream add AUDIT \
    --subjects "audit.>" \
    --retention limits \
    --storage file \
    --replicas 1 \
    --max-age "$AUDIT_MAX_AGE" \
    --discard new \
    --max-msgs=-1 --max-bytes=-1 --max-msg-size=-1 \
    --dupe-window 2m \
    --no-allow-rollup --no-deny-delete --no-deny-purge \
    --defaults
  echo "stream AUDIT created"
}

# `edge.>` carries the platform's own certificate control messages. converge_subjects adds it to
# an existing TENANCY stream, so this is a normal deploy rather than a stream recreate.
ensure_stream TENANCY      "tenant.>,plugin.instance.>,membership.>,edge.>,platform.>" limits
ensure_stream CMS          "content.>"                               limits
ensure_stream MEDIA        "media.process.>"                         work
ensure_stream MEDIA_EVENTS "media.processed,media.failed"            limits
# The wildcard is load-bearing. Publishes are routed by render mode --
# site.publish.requested.staticfiles / .staticprerender / .reactapp -- so that site-builder
# can drain them on separate consumers and a 30-second React build never sits in front of a
# 340-millisecond bundle extract. `site.publish.>` already covered every one of those, which
# is why the split needed no stream change; keep it a wildcard.
ensure_stream SITES        "site.publish.>"                          work
ensure_stream SITES_EVENTS "site.published,site.build.failed,site.settings.changed" limits
ensure_stream ANALYTICS    "analytics.>"                             limits
# Anonymous beacons: capped, so a flood discards its own oldest hits instead of filling the
# store every other stream publishes into. Converged on an existing stream, like AUDIT's age.
ANALYTICS_MAX_BYTES=268435456
if [ "$(nats --server "$NATS_URL" stream info ANALYTICS -j | jq -r '.config.max_bytes')" != "$ANALYTICS_MAX_BYTES" ]; then
  echo "  capping ANALYTICS at $ANALYTICS_MAX_BYTES bytes"
  nats --server "$NATS_URL" stream edit ANALYTICS --max-bytes "$ANALYTICS_MAX_BYTES" -f
fi
# CHAT (chat.>) is no longer provisioned: chat messages are the LiveChat plugin's own events
# on PLUGIN_EVENTS. A stream left on an existing server holds nothing new and ages out.
ensure_stream EMAIL        "email.>"                                 work
# Inbound notification requests from services that cannot write the notifications
# schema. limits retention, not work: a work queue removes a message on ack and permits
# only one consumer per subject filter, which would make admin-api's ingest the only
# thing that could ever read this.
ensure_stream NOTIFY       "notify.>"                                limits
# Plugin contracts (docs/adr/0016). "plugins." not "plugin.": TENANCY owns plugin.instance.>,
# and overlapping subjects between streams are refused. Events fan out to one durable per
# subscribing plugin (limits); jobs are a work queue drained by admin-api.
ensure_stream PLUGIN_EVENTS "plugins.events.>"                        limits
ensure_stream PLUGIN_JOBS  "plugins.jobs.>"                           work
# Background jobs (docs/adr/0024). JOBS carries run requests, one subject per lane
# (jobs.run.tenant.>, jobs.run.platform.>), so each worker pool's durable filters on its own
# lane -- a work queue refuses overlapping filters. The ledger row is the record; a message
# lost here is republished by the redispatch sweep.
ensure_stream JOBS         "jobs.run.>"                               work
# Hints about the ledger: jobs.changed (pushed to browsers) and jobs.state (progress from
# workers with no grant on the jobs schema). An hour is plenty: every consumer of these is
# live, and a progress tick an hour old is noise.
ensure_stream JOBS_EVENTS  "jobs.changed,jobs.state"                 limits 1h
ensure_audit_stream

# ---------------------------------------------------------------------------
# Retired durables
#
# A durable consumer outlives the code that bound it, and an orphaned one holds the
# stream's ack floor down forever -- so the stream keeps every message behind it and
# grows without bound, while every outward sign says the deploy went fine. Clearing
# one used to be a runbook chore performed once, by whoever read the runbook.
#
# Add a line here when a durable's binder is deleted or converted to an ephemeral
# consumer. It is safe while the service runs: nothing binds these any more.
# ---------------------------------------------------------------------------
retire_consumer() {
  stream="$1"; consumer="$2"
  if nats --server "$NATS_URL" consumer info "$stream" "$consumer" >/dev/null 2>&1; then
    nats --server "$NATS_URL" consumer rm "$stream" "$consumer" -f
    echo "retired consumer $stream/$consumer"
  fi
}

# site-host moved to an ephemeral ordered consumer so every replica sees every
# site.published, rather than one replica seeing each.
retire_consumer SITES site-host-cache
# ...and its twin on SITES_EVENTS, where site.published moved: found by the 2026-09-26 load
# test as a permanent 147-message "backlog" in pipeline_jetstream_pending (bound 2026-08-26,
# nothing pulling since). limits retention, so it pinned no data -- it only lied on dashboards.
retire_consumer SITES_EVENTS site-host-cache

# The pre-split publish subject. `site-builder` still binds site.publish.requested so that a
# message written by an admin-api from before the queue split is still built during the
# rolling deploy that introduces it -- a work-queue stream never delivers or removes a message
# no filter matches, so without it that build would sit in Queued until the reaper failed it.
#
# UNCOMMENT ONE RELEASE AFTER THE SPLIT SHIPPED (2026-09-03), and delete the Legacy() lane in
# src/Services/Dcms.SiteBuilder/SiteBuildLane.cs in the same change. That lane logs a warning
# for every message it drains, so the logs answer "is anything still publishing there" before
# you do.
#
# retire_consumer SITES site-builder

echo "JetStream provisioning complete."
nats --server "$NATS_URL" stream ls
