#!/usr/bin/env bash
#
# Applies DCMS's Vault configuration: mounts, transit keys, one policy per service, and an
# AppRole per service bound to that policy. Idempotent — safe to run on every deploy.
#
# Deliberately the `vault` CLI and not Terraform. Terraform would need state, and the state
# for a secrets manager is itself sensitive and has to live somewhere with its own backup and
# locking story. Everything here is convergent, so re-running is the whole mechanism.
#
# Secret VALUES are never written by this script, with one bounded exception. Values are
# entered by an operator, once, and the pipeline only asserts they exist (see --check): a
# deploy that could rewrite secrets is a deploy that can silently replace them.
#
# `--seed` is that exception, and it is narrow on purpose. It writes only secrets that (a) no
# human ever needs to know, because nothing outside this platform consumes them, and (b) do
# not yet exist. It NEVER overwrites. An operator inventing a database password by hand is not
# more secure than 32 bytes from urandom -- it is less -- but rewriting one that services are
# already using is an outage, so the two cases are kept strictly apart.
#
# Secrets a human must know or that come from outside (SMTP, Forgejo, Google, the SuperAdmin
# password) are never seeded. They have no correct value this script could invent.
#
# Usage:
#   VAULT_ADDR=... VAULT_TOKEN=<admin token> infra/vault/apply.sh [--check] [--print-role-ids]
#
# In its default mode it ALSO issues this host any AppRole credentials it is missing, straight
# into .env -- see the end of this file for what leaving that as a printed instruction cost.
#
#   --check           Assert required paths and keys exist. Changes nothing. Exit 1 if not.
#   --seed            Generate the MACHINE-ONLY secrets that are absent. Never overwrites.
#                     scripts/deploy.sh runs this on every deploy, before the roll -- it is
#                     convergent, so a key added to the seed block below lands on its own.
#   --no-provision    Apply policies and roles only; do not touch .env. For running this
#                     against a Vault from a machine that is not the deployment host.
#   --print-role-ids  Print each service's role_id (not secret). For provisioning a node.
#
# No host needs the vault binary installed. Every policy is piped on stdin rather than passed
# as a filename, so `vault` can be a one-line shim that execs into the running container:
#
#   PATH="$(pwd)/infra/vault/bin:$PATH" infra/vault/apply.sh
#
# See infra/vault/bin/vault. Passing filenames would not work through such a shim -- the path
# would be resolved inside the container, where the policies directory is not mounted.

set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")"

REPO_ROOT=$(cd ../.. && pwd)

# One list, shared with provision-host.sh -- see infra/vault/services.sh for what two copies
# of it cost.
. "$(pwd)/services.sh"
SERVICES="$DCMS_VAULT_SERVICES"

# Issuing this host its AppRole credentials is part of applying the configuration, not a
# follow-up (see the end of this file). --no-provision is for applying policies from a machine
# that is not the target -- there is no .env there worth writing to.
PROVISION=1

# Keys that must exist in secret/dcms/shared for any deployment to work. Presence only --
# this never reads a value.
REQUIRED_SHARED=""

# Per-service required keys. A missing one here is a service that will boot and then fail in a
# way that looks unrelated, which is exactly what the assertion exists to prevent.
#
# This list grew as values moved out of .env, and it has to keep tracking them: the compose
# overlays no longer carry any of these, so a path missing a key is now a service that does
# not start rather than one that quietly uses a stale environment value. Asserting here means
# the deploy stops before anything rolls, with the path and key named.
#
# Deliberately NOT listed, and each for a reason:
#   Authentication__Google__*   optional -- absent simply hides the sign-in button
#   GoogleDrive__*              admin-api; optional -- absent hides the console's Drive import
#   PageSpeed__ApiKey           admin-api; optional -- absent, site audits say the platform is not set up
#   Email__User/__Password      a relay on a private network may need no auth
#   Alerting__WebhookSecret     shared with the Grafana container, so it stays in .env
#
# Four pairs here must AGREE, and `--seed` generates each pair together so they cannot
# disagree at creation time:
#
#   admin-api/Platform__DbPassword  ==  the password inside
#   platform-api/ConnectionStrings__Postgres
#     admin-api is the schema owner and the only thing that can ALTER the dcms_platform role;
#     platform-api is the only thing that connects as it. Neither can hold the other's copy:
#     the config provider reads secret/dcms/<own service> and nothing else.
#
#   platform-api/Observability__LogJanitorSecret  ==  log-janitor/LOG_JANITOR_SECRET
#     One is the caller, the other the callee. A mismatch is a 401 on truncate and nothing else.
#
#   identity/Identity__PlatformApiService__Secret  ==  platform-api/ServiceClient__ClientSecret
#     The client-credentials secret for dcms-platform-api-service, the confidential client the
#     console's API uses to reach admin-api's internal console endpoints. Deliberately NOT the
#     dcms-admin-api secret: content-api holds that one, and sharing it would hand content-api
#     the dcms.console scope as well. A mismatch is every proxied console call failing to get
#     a token, which surfaces as 500s on the console's audit, certificate and tenant pages.
#
#   identity/Identity__RealmAdminService__Secret  ==  admin-api/Realms__ClientSecret
#     The client-credentials secret for dcms-realm-admin, the only client holding dcms.realms
#     (ADR 0022): admin-api managing tenants' site users. Its own client for the same reason as
#     the one above -- content-api holds the dcms-admin-api secret and serves the public sites.
#     A mismatch is every User Authentication screen answering 502.
required_keys_for() {
  case "$1" in
    identity)     echo "Audit__ChainKey Identity__AdminApiService__Secret Identity__PlatformApiService__Secret Identity__RealmAdminService__Secret Identity__SuperAdmin__Password Identity__SigningCertificate Identity__EncryptionCertificate" ;;
    admin-api)    echo "Audit__ChainKey ServiceClient__ClientSecret Realms__ClientSecret Forgejo__Token Forgejo__AdminToken Forgejo__WebhookSecret Platform__DbPassword" ;;
    # Mirrored from admin-api's path by mirror_worker_secrets below, never written by hand.
    jobs-worker)  echo "Audit__ChainKey ServiceClient__ClientSecret Realms__ClientSecret Forgejo__Token Forgejo__AdminToken Forgejo__WebhookSecret" ;;
    content-api)  echo "Audit__ChainKey ServiceClient__ClientSecret Visitor__SigningKey" ;;
    media-worker) echo "Audit__ChainKey" ;;
    site-host)    echo "Audit__ChainKey" ;;
    ai-gateway)   echo "Audit__ChainKey Ai__Defaults__Provider Ai__Defaults__Model" ;;
    email-worker) echo "Email__Host Email__Port Email__FromAddress" ;;
    platform-api) echo "ConnectionStrings__Postgres Observability__LogJanitorSecret ServiceClient__ClientSecret" ;;
    log-janitor)  echo "LOG_JANITOR_SECRET" ;;
    *)            echo "" ;;
  esac
}

MODE="apply"
for arg in "$@"; do
  case "$arg" in
    --check)          MODE="check" ;;
    --seed)           MODE="seed" ;;
    --print-role-ids) MODE="role-ids" ;;
    --no-provision)   PROVISION=0 ;;
    *) echo "apply.sh: unknown argument $arg" >&2; exit 2 ;;
  esac
done

command -v vault >/dev/null || { echo "apply.sh: the vault CLI is required" >&2; exit 2; }
: "${VAULT_ADDR:?VAULT_ADDR must be set}"

# ---------------------------------------------------------------------------
# Authentication
# ---------------------------------------------------------------------------
#
# Log in with the host's own ops AppRole when no token was supplied. This is the credential
# that exists for exactly this work -- dcms-ops, provisioned once per host into
# ~/.dcms/vault-ops.env (0600 in a 0700 directory, deliberately outside the tree CI rsyncs
# into) -- and using it means applying the Vault configuration needs no secret carried in by
# hand, pasted into a terminal, or left in a shell's history.
#
# That matters more than convenience. This script had not been re-run since `edge` was added
# to its service list, so the dcms-edge policy, its AppRole and the dcms-tls-keys transit key
# did not exist at all on the deployed host. Every TLS handshake on every hostname was refused
# because a command whose only prerequisite was a token nobody had to hand went un-run.
#
# An explicit VAULT_TOKEN still wins: root, or a scoped token minted for one run.
OPS_ENV="${DCMS_VAULT_OPS_ENV:-$HOME/.dcms/vault-ops.env}"
if [ -z "${VAULT_TOKEN:-}" ] && [ -f "$OPS_ENV" ]; then
  # In a subshell so the file's VAULT_ADDR cannot silently retarget this run at another Vault.
  VAULT_TOKEN=$(
    . "$OPS_ENV"
    vault write -field=token auth/approle/login \
      role_id="$VAULT_OPS_ROLE_ID" secret_id="$VAULT_OPS_SECRET_ID"
  ) || { echo "apply.sh: could not log in with the ops AppRole in $OPS_ENV" >&2; exit 1; }
  export VAULT_TOKEN
  echo "==> Authenticated with the host's dcms-ops AppRole ($OPS_ENV)"
fi

if [ -z "${VAULT_TOKEN:-}" ]; then
  echo "apply.sh: no VAULT_TOKEN, and no ops AppRole at $OPS_ENV" >&2
  echo "  Set VAULT_TOKEN for this run, or provision the host an ops credential there." >&2
  exit 2
fi

# The ops policy cannot rewrite itself, by design -- see the dcms-ops step below, which reports
# and skips a 403 there rather than failing the run.

# ---------------------------------------------------------------------------
# seed: generate the machine-only secrets that are absent
# ---------------------------------------------------------------------------

# 32 bytes of urandom, base64url, no padding. Safe inside a Postgres connection string and a
# bearer header without quoting, which is the whole reason for restricting the alphabet.
generate_secret() {
  head -c 32 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n'
}

# Adds a key to a path, or creates the path with it. -cas=0 creates only: a patch that failed for any
# other reason must not become a put, which would leave the path with this one key and hide the rest.
write_key() {
  vault kv patch -mount=secret "${1#secret/}" "$2=$3" >/dev/null 2>&1 \
    || vault kv put -mount=secret -cas=0 "${1#secret/}" "$2=$3" >/dev/null
}

# Writes one key only if it is absent. Every seeded value goes through here, so "never
# overwrite" is one function rather than a rule each caller has to remember.
seed_key() {
  path="$1"; key="$2"; value="$3"
  if answer=$(vault kv get -field="$key" "$path" 2>&1 >/dev/null); then
    echo "  keep    $path -> $key (already set)"
    return 0
  fi
  # Only Vault saying it is not there means that. Any other failure (Vault out of reach, a refused
  # token) would replace a value that is in use.
  case "$answer" in
    *"No value found"*|*"not present in secret"*) ;;
    *) echo "  FAILED  $path -> $key could not be read: $answer" >&2; return 1 ;;
  esac
  write_key "$path" "$key" "$value"
  echo "  seeded  $path -> $key"
}

# Writes one key whatever it holds. Only for converging the halves of a pair onto one value,
# or replacing a value this repository publishes -- never for an operator's own secret.
put_key() {
  path="$1"; key="$2"; value="$3"
  write_key "$path" "$key" "$value"
  echo "  wrote   $path -> $key"
}

read_key() { vault kv get -field="$2" "$1" 2>/dev/null || true; }

# True for a service-client secret identity falls back to in Development, which is published in
# IdentitySeeder.cs. Compared by sha256 so this file does not repeat them. A deployment first
# seeded before Vault held the real value may still carry one (F107): it is replaced, not kept.
is_published_secret() {
  case "$(printf %s "$1" | sha256sum | cut -c1-64)" in
    ddaf8014f2361aea0224bab3ed30b46dea56a51f1e57c4b680360a6d3986c2be) return 0 ;;  # dcms-admin-api
    a29c5d44d35b6beb5863ad5c2d117d5eaa11222db4880b9f63c8aef4453bcb87) return 0 ;;  # dcms-platform-api-service
    *) return 1 ;;
  esac
}

if [ "$MODE" = "seed" ]; then
  echo "==> Seeding machine-only secrets (existing values are never replaced)"

  # The dcms_platform role's password, in the two paths that must agree. Generated ONCE here
  # and written to both, which is what stops them from disagreeing: admin-api ALTERs the role
  # to this value, platform-api connects with it, and neither can read the other's path.
  if vault kv get -field=Platform__DbPassword secret/dcms/admin-api >/dev/null 2>&1 \
     && vault kv get -field=ConnectionStrings__Postgres secret/dcms/platform-api >/dev/null 2>&1; then
    echo "  keep    the platform DB password (both halves already set)"
  else
    platform_pw="$(generate_secret)"
    seed_key secret/dcms/admin-api Platform__DbPassword "$platform_pw"
    # The whole connection string, not just the password: it is what the config provider maps
    # to ConnectionStrings:Postgres, and assembling it in compose would put half a credential
    # back in a file we are trying to empty.
    seed_key secret/dcms/platform-api ConnectionStrings__Postgres \
      "Host=postgres;Port=5432;Database=dcms;Username=dcms_platform;Password=$platform_pw"
  fi

  # The token platform-api authenticates to the log-janitor sidecar with. Seeded even when the
  # janitor is not deployed: it costs nothing, and it means enabling the profile later is a
  # compose flag rather than a secrets task.
  if vault kv get -field=Observability__LogJanitorSecret secret/dcms/platform-api >/dev/null 2>&1 \
     && vault kv get -field=LOG_JANITOR_SECRET secret/dcms/log-janitor >/dev/null 2>&1; then
    echo "  keep    the log-janitor token (both halves already set)"
  else
    janitor_secret="$(generate_secret)"
    seed_key secret/dcms/platform-api Observability__LogJanitorSecret "$janitor_secret"
    seed_key secret/dcms/log-janitor LOG_JANITOR_SECRET "$janitor_secret"
  fi

  # The console API's client-credentials secret, in the two paths that must agree. Identity
  # seeds the client with it; platform-api presents it. Machine-only in the strictest sense --
  # no human ever types this one, and nothing outside this compose network can use it.
  if is_published_secret "$(read_key secret/dcms/identity Identity__PlatformApiService__Secret)" \
     || is_published_secret "$(read_key secret/dcms/platform-api ServiceClient__ClientSecret)"; then
    # A published development value: replace both halves. Identity converges the client to it.
    console_rotated="$(generate_secret)"
    put_key secret/dcms/identity Identity__PlatformApiService__Secret "$console_rotated"
    put_key secret/dcms/platform-api ServiceClient__ClientSecret "$console_rotated"
  elif vault kv get -field=Identity__PlatformApiService__Secret secret/dcms/identity >/dev/null 2>&1 \
     && vault kv get -field=ServiceClient__ClientSecret secret/dcms/platform-api >/dev/null 2>&1; then
    echo "  keep    the console service-client secret (both halves already set)"
  else
    console_secret="$(generate_secret)"
    seed_key secret/dcms/identity Identity__PlatformApiService__Secret "$console_secret"
    seed_key secret/dcms/platform-api ServiceClient__ClientSecret "$console_secret"
  fi

  # The dcms-admin-api client's secret, in the three paths that must agree: identity seeds the
  # client with it, admin-api (and jobs-worker, mirrored below) and content-api present it.
  # Identity no longer falls back to a published value outside Development (F107), so an absent
  # one here is a client that is not seeded. Converges rather than only filling gaps: the first
  # usable value found wins and every half is set to it; a published one is never usable.
  admin_client_secret=""
  for spot in "secret/dcms/identity Identity__AdminApiService__Secret" \
              "secret/dcms/admin-api ServiceClient__ClientSecret" \
              "secret/dcms/content-api ServiceClient__ClientSecret"; do
    # shellcheck disable=SC2086 # two words on purpose: path and key
    set -- $spot
    value="$(read_key "$1" "$2")"
    if [ -n "$value" ] && ! is_published_secret "$value"; then admin_client_secret="$value"; break; fi
  done
  [ -n "$admin_client_secret" ] || admin_client_secret="$(generate_secret)"
  for spot in "secret/dcms/identity Identity__AdminApiService__Secret" \
              "secret/dcms/admin-api ServiceClient__ClientSecret" \
              "secret/dcms/content-api ServiceClient__ClientSecret"; do
    # shellcheck disable=SC2086
    set -- $spot
    if [ "$(read_key "$1" "$2")" = "$admin_client_secret" ]; then
      echo "  keep    $1 -> $2 (agrees)"
    else
      put_key "$1" "$2" "$admin_client_secret"
    fi
  done

  # The realm admin client's secret (ADR 0022), in the two paths that must agree.
  if vault kv get -field=Identity__RealmAdminService__Secret secret/dcms/identity >/dev/null 2>&1 \
     && vault kv get -field=Realms__ClientSecret secret/dcms/admin-api >/dev/null 2>&1; then
    echo "  keep    the realm admin client secret (both halves already set)"
  else
    realms_secret="$(generate_secret)"
    seed_key secret/dcms/identity Identity__RealmAdminService__Secret "$realms_secret"
    seed_key secret/dcms/admin-api Realms__ClientSecret "$realms_secret"
  fi

  echo
  echo "Seeded. Secrets that must come from outside this platform are NOT seeded and remain"
  echo "an operator's job -- run --check to see which are still missing."
  exit 0
fi

# ---------------------------------------------------------------------------
# check: assert, change nothing
# ---------------------------------------------------------------------------

if [ "$MODE" = "check" ]; then
  missing=0

  for key in $REQUIRED_SHARED; do
    if ! vault kv get -field="$key" secret/dcms/shared >/dev/null 2>&1; then
      echo "MISSING  secret/dcms/shared -> $key" >&2
      missing=1
    fi
  done

  for svc in $SERVICES; do
    for key in $(required_keys_for "$svc"); do
      if ! vault kv get -field="$key" "secret/dcms/$svc" >/dev/null 2>&1; then
        echo "MISSING  secret/dcms/$svc -> $key" >&2
        missing=1
      fi
    done
  done

  if [ "$missing" -ne 0 ]; then
    echo >&2
    echo "Refusing the deploy: required secrets are absent. A service started without these" >&2
    echo "does not fail cleanly -- it falls back to a development default or to nothing at all." >&2
    exit 1
  fi

  echo "vault: all required secrets present."
  exit 0
fi

# ---------------------------------------------------------------------------
# role-ids: what a node needs to authenticate its services
# ---------------------------------------------------------------------------

if [ "$MODE" = "role-ids" ]; then
  for svc in $SERVICES; do
    id=$(vault read -field=role_id "auth/approle/role/dcms-$svc/role-id" 2>/dev/null || echo "-")
    printf '%-16s %s\n' "$svc" "$id"
  done
  exit 0
fi

# ---------------------------------------------------------------------------
# apply
# ---------------------------------------------------------------------------

echo "==> Secrets engines"

if ! grep -q '"secret/"' <<<"$(vault secrets list -format=json)"; then
  vault secrets enable -path=secret -version=2 kv
  echo "  enabled kv-v2 at secret/"
else
  echo "  kv-v2 at secret/ exists"
fi

if ! grep -q '"transit/"' <<<"$(vault secrets list -format=json)"; then
  vault secrets enable transit
  echo "  enabled transit/"
else
  echo "  transit/ exists"
fi

# Existing key. Tenant AI provider keys are encrypted with it, so it must never be recreated:
# a new key of the same name cannot decrypt existing ciphertext, and every tenant's stored
# provider key becomes unreadable. `vault write -f` on an existing key is a no-op.
vault write -f transit/keys/dcms-tenant-secrets >/dev/null
echo "  transit key dcms-tenant-secrets present"

# For encrypting the shared Data Protection key ring at rest (see
# Dcms.Shared.Data.DataProtection). Same warning: recreating it invalidates the key ring,
# which logs everyone out and strands the Forgejo outbox.
vault write -f transit/keys/dcms-dataprotection >/dev/null
echo "  transit key dcms-dataprotection present"

# Tenant Meta (Facebook/Instagram) OAuth tokens. Deliberately a SEPARATE key from
# dcms-tenant-secrets: admin-api needs to decrypt these (it is what calls the Graph API), and
# putting them on the AI key would have handed the admin plane decrypt over every tenant's AI
# provider key as a side effect. Same warning as above -- never recreate it, or every stored
# connection becomes unreadable and every tenant has to reconnect.
vault write -f transit/keys/dcms-social-tokens >/dev/null
echo "  transit key dcms-social-tokens present"

# Plugin instance credentials (plugins.plugin_secrets, the dcms.secrets@1 platform contract).
# Separate from dcms-social-tokens for the same containment reason, and granted -- both
# directions -- to admin-api only: plugin code that needs a credential runs there (admin routes,
# jobs, event handlers). content-api hosts the same plugins but gets neither direction, so a
# plugin route on the public plane can never turn a stored credential back into plaintext.
# Never recreate it: every stored plugin secret would become unreadable.
vault write -f transit/keys/dcms-plugin-secrets >/dev/null
echo "  transit key dcms-plugin-secrets present"

# Environment secrets (tenancy.environment_variables, ADR 0044): the per-environment values that
# configuration names as ${{ secrets.NAME }}. Both directions to admin-api and jobs-worker only:
# setting one re-applies what uses it (admin-api), a deployment resolves them (jobs-worker).
# Never recreate it: every stored environment secret would become unreadable.
vault write -f transit/keys/dcms-environment-secrets >/dev/null
echo "  transit key dcms-environment-secrets present"

# External API connections' credentials (cms.api_connections, Mode D). Its own key, both
# directions to admin-api only: admin-api is what calls the tenant's API and stores the result
# (cms.api_snapshots), and content-api serves those snapshots without ever needing the
# credential. Never recreate it: every stored connection credential would become unreadable.
vault write -f transit/keys/dcms-api-connections >/dev/null
echo "  transit key dcms-api-connections present"

# TLS private keys and the ACME account key, held by the edge. A separate key again, and for the
# sharpest version of the same reason: the edge is the process an anonymous request from the
# internet reaches first, and a shared key would make a compromise there decrypt every tenant's
# AI provider key and Meta token too. Same warning as above -- recreating it makes every stored
# certificate unusable, and the platform reissues them all at once against the CA's rate limit.
vault write -f transit/keys/dcms-tls-keys >/dev/null
echo "  transit key dcms-tls-keys present"

# The edge's Data Protection key ring (edge.data_protection_keys), which protects the session
# cookie the edge asserts to Grafana, Forgejo and the admin API. A separate key from
# dcms-dataprotection for the same reason as above: a compromise of the public ingress must not
# decrypt identity's cookies or the queued git credentials that share the platform ring. Same
# warning -- recreating it makes the wrapped ring entries unreadable, which signs everyone out
# of the console.
vault write -f transit/keys/dcms-edge-dataprotection >/dev/null
echo "  transit key dcms-edge-dataprotection present"

# Tenant realms' sign-in provider client secrets (identity.realm_providers, ADR 0022): each
# tenant's own Google / Entra / OIDC client. Both directions to identity only -- it is what
# spends them, in the code exchange -- so no tenant-facing service, and not admin-api, can
# turn one back into plaintext. Never recreate it: every provider would stop signing anyone in
# until its tenant re-entered the secret.
vault write -f transit/keys/dcms-realm-secrets >/dev/null
echo "  transit key dcms-realm-secrets present"

echo "==> Policies"
for svc in $SERVICES; do
  vault policy write "dcms-$svc" - < "policies/dcms-$svc.hcl" >/dev/null
  echo "  dcms-$svc"
done

# The operator/CI policy. Applied here rather than by hand because it is what makes revoking
# the root token possible: everything this script does, it does within dcms-ops.
#
# Except this line, when run BY dcms-ops -- the policy denies writing itself, deliberately, so
# that a compromised ops credential cannot grant itself more. That makes this the one step of
# an otherwise self-sufficient script that needs a credential above ops, which is the correct
# shape: changing what the operator may do is not an operator-level change. So a 403 here is
# reported and skipped rather than failing the run, and everything after it still applies.
if vault policy write dcms-ops - < policies/dcms-ops.hcl >/dev/null 2>&1; then
  echo "  dcms-ops"
else
  echo "  dcms-ops SKIPPED (this token may not rewrite its own policy)"
  echo "    To change it, mint a root token from the recovery keys:"
  echo "      vault operator generate-root -init && vault operator generate-root"
fi

# ---------------------------------------------------------------------------
# jobs-worker's secrets: mirrored from admin-api's path
# ---------------------------------------------------------------------------
#
# jobs-worker runs the background work that used to run inside admin-api (ADR 0036): the same
# code, so the same secrets -- the audit chain key (a different one would break every record's
# verification), the service-client and realm secrets, Forgejo, and the external API keys
# (Google Drive, PageSpeed, YouTube). It reads its own path under its own AppRole, and this
# copies admin-api's values there on every deploy, so an operator still writes a secret ONCE,
# into secret/dcms/admin-api, and a rotation reaches the worker on the next deploy.
#
# Everything except the deny list: the worker ran with all of admin-api's secrets until now,
# and a key it needs but this forgot would fail a job months later. Platform__DbPassword is
# denied because only admin-api's tenancy migrator uses it (to set the console role's password).
#
# Values travel over stdin (key=-), never argv, so they do not show in the host's process list.
# Written only when they differ, so an unchanged deploy writes nothing.
WORKER_SECRET_DENY="Platform__DbPassword"
mirror_worker_secrets() {
  echo "==> jobs-worker secrets (mirrored from secret/dcms/admin-api)"
  if ! vault kv get -mount=secret dcms/admin-api >/dev/null 2>&1 </dev/null; then
    echo "  secret/dcms/admin-api is empty here; nothing to mirror"
    return 0
  fi
  worker_exists=1
  vault kv get -mount=secret dcms/jobs-worker >/dev/null 2>&1 </dev/null || worker_exists=0
  # The key names: the table's Data section, first column.
  keys=$(vault kv get -mount=secret -format=table dcms/admin-api </dev/null \
    | awk '/^=+ Data =+$/ { data=1; next } data && NF && $1 != "Key" && $1 !~ /^-+$/ { print $1 }')
  for key in $keys; do
    case " $WORKER_SECRET_DENY " in *" $key "*) continue ;; esac
    value=$(vault kv get -mount=secret -field="$key" dcms/admin-api </dev/null)
    current=$(vault kv get -mount=secret -field="$key" dcms/jobs-worker 2>/dev/null </dev/null || true)
    if [ "$worker_exists" = 1 ] && [ "$value" = "$current" ]; then
      continue
    fi
    if [ "$worker_exists" = 1 ]; then
      printf '%s' "$value" | vault kv patch -mount=secret dcms/jobs-worker "$key=-" >/dev/null
    else
      printf '%s' "$value" | vault kv put -mount=secret -cas=0 dcms/jobs-worker "$key=-" >/dev/null
      worker_exists=1
    fi
    echo "  mirrored $key"
  done
}
mirror_worker_secrets

echo "==> AppRole auth"
if ! grep -q '"approle/"' <<<"$(vault auth list -format=json)"; then
  vault auth enable approle
  echo "  enabled approle"
else
  echo "  approle enabled"
fi

for svc in $SERVICES; do
  # secret_id_num_uses=0: the id is reusable, because a service restarts and must log in again
  # without a human minting a new one. token_ttl/token_max_ttl keep the ISSUED token short --
  # that is where the expiry protection lives, and unlike the old static token it renews itself
  # simply by the service restarting.
  vault write "auth/approle/role/dcms-$svc" \
    token_policies="dcms-$svc" \
    token_ttl=1h \
    token_max_ttl=4h \
    secret_id_num_uses=0 \
    secret_id_ttl=0 >/dev/null
  echo "  role dcms-$svc -> policy dcms-$svc"
done

# The ops role. Created, never given a secret_id here: minting one on every run would rotate
# the operator's credential behind their back, and this script runs on every deploy.
#
#   vault write -f -field=secret_id auth/approle/role/dcms-ops/secret-id
#
# Longer TTLs than a service role because this is used interactively and by CI jobs that run
# for minutes, not by a process that logs in again whenever it restarts.
vault write auth/approle/role/dcms-ops \
  token_policies="dcms-ops" \
  token_ttl=1h \
  token_max_ttl=8h \
  secret_id_num_uses=0 \
  secret_id_ttl=0 >/dev/null
echo "  role dcms-ops -> policy dcms-ops"

# ---------------------------------------------------------------------------
# Credentials into this host's .env
# ---------------------------------------------------------------------------
#
# DONE, not printed. This used to end with a line telling the operator to run
# provision-host.sh, and prose at the end of a successful script is a step that gets read
# once and skipped forever after. It was: `edge` was added to the service list above, the
# role and the policy and the transit key were all created for it, and nobody re-ran the
# command in this message -- so the one service terminating TLS had no credential, could
# neither store nor read a private key, and refused every handshake on every hostname. The
# platform was dark and the cause was a sentence nobody re-read.
#
# provision-host.sh keeps whatever is already set (--rotate to replace), so running it every
# time costs nothing and closes the gap permanently: adding a service to services.sh is now
# the entire change, and it cannot be half-done.
if [ "$PROVISION" = 1 ] && [ -f "$REPO_ROOT/.env" ]; then
  echo
  "$REPO_ROOT/infra/vault/provision-host.sh" --all
elif [ "$PROVISION" = 1 ]; then
  echo
  echo "==> No .env here, so no credentials were issued."
  echo "    Run this again on the target host, or there: infra/vault/provision-host.sh --all"
fi

echo
echo "Applied. Secret VALUES are not managed here -- write them once with:"
echo "  vault kv put secret/dcms/shared    <key>=<value> ..."
echo "  vault kv put secret/dcms/<service> <key>=<value> ..."
