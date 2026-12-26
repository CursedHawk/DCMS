#!/bin/sh
# Keeps the edge's country and network databases current: DB-IP Lite, one file a month, no account
# needed. CC BY 4.0 -- the access dashboard carries the attribution the licence asks for.
#
# A failed download changes nothing: the edge keeps the file it has, or answers "unknown".
set -u

DIR="${GEOIP_DIR:-/geoip}"

fetch() { # <country|asn> <YYYY-MM>
    [ "$(cat "$DIR/$1.month" 2>/dev/null)" = "$2" ] && return 0
    tmp="$DIR/.$1.tmp"
    if wget -q -T 60 -O "$tmp.gz" "https://download.db-ip.com/free/dbip-$1-lite-$2.mmdb.gz" \
        && gunzip -f "$tmp.gz"; then
        # Renamed, not written in place: the edge may read it at any moment.
        chmod 644 "$tmp" && mv "$tmp" "$DIR/$1.mmdb" && echo "$2" > "$DIR/$1.month"
        echo "$1 database is $2"
    else
        rm -f "$tmp" "$tmp.gz"
        return 1
    fi
}

while true; do
    this=$(date -u +%Y-%m)
    # A new month's file can be a day late: a host with none at all takes last month's meanwhile.
    last=$(date -u -d "@$(( $(date -u +%s) - $(date -u +%d | sed 's/^0//') * 86400 ))" +%Y-%m)
    for db in country asn; do
        fetch "$db" "$this" || [ -f "$DIR/$db.mmdb" ] || fetch "$db" "$last" \
            || echo "$db database could not be downloaded; trying again later" >&2
    done
    [ "${1:-}" = "--once" ] && exit 0
    sleep 21600
done
