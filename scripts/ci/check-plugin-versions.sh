#!/usr/bin/env bash
# ADR 0047: a change under a plugin's folder (its admin/ screens included) must raise the
# plugin's <PluginVersion>. A released version is written once per platform, so the same version
# with other code would never reach anyone pinned to it -- or worse, would differ by environment.
#
# Usage: check-plugin-versions.sh [base-ref]   (default: CI_COMMIT_BEFORE_SHA, else origin/master)
set -euo pipefail

base="${1:-${CI_COMMIT_BEFORE_SHA:-}}"
if [[ -z "$base" || "$base" =~ ^0+$ ]]; then base="origin/master"; fi
if ! git cat-file -e "$base^{commit}" 2>/dev/null; then
  git fetch --quiet --depth=1 origin "$base" 2>/dev/null || true
fi
if ! git cat-file -e "$base^{commit}" 2>/dev/null; then
  echo "check-plugin-versions: base $base is not available; skipped." >&2
  exit 0
fi

version_at() { # <rev> <csproj> -> the declared PluginVersion, 1.0.0 when none
  local v
  v=$(git show "$1:$2" 2>/dev/null | sed -n 's:.*<PluginVersion>\(.*\)</PluginVersion>.*:\1:p' | head -1)
  echo "${v:-1.0.0}"
}
newer() { # <a> <b>: true when a > b
  [[ "$1" != "$2" && "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -1)" == "$1" ]]
}

failed=0
for dir in src/Plugins/Dcms.Plugins.*/ samples/Dcms.Plugins.*/; do
  dir="${dir%/}"
  name="$(basename "$dir")"
  case "$name" in *.Api|Dcms.Plugins.All|Dcms.Plugins.Meta.Core) continue ;; esac
  csproj="$dir/$name.csproj"
  [[ -f "$csproj" ]] || continue
  git cat-file -e "$base:$csproj" 2>/dev/null || continue # a new plugin
  if git diff --quiet "$base" HEAD -- "$dir" ':!**/node_modules/**' ':!**/*.md'; then continue; fi
  before="$(version_at "$base" "$csproj")"
  after="$(version_at HEAD "$csproj")"
  if ! newer "$after" "$before"; then
    echo "ERROR: $name changed but its PluginVersion is still $after (was $before). Raise <PluginVersion> in $csproj (ADR 0047)."
    failed=1
  fi
done
exit "$failed"
