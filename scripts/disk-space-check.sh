#!/usr/bin/env bash
#
# Fail when a filesystem the production pack writes to is nearly full.
#
# `backup-freshness.sh` answers whether a new backup exists. It cannot answer the failure that stops
# the database and the backup in the same minute: a full disk. This check reads `df` for the
# directories the pack writes (the Docker volume store, the backup staging directory and the
# checkout that holds prod.env) and fails when a filesystem's used percent is over the limit, so
# the daily systemd timer's OnFailure alert reaches the receiver.
#
# Environment:
#   RMA_DISK_PATHS              colon-separated paths to check, default
#                               /var/lib/docker/volumes:/var/backups/aienabledrma:/srv/aienabledrma
#   RMA_DISK_MIN_FREE_PERCENT   free space that must remain, whole percent 1..99, default 10
#
# Requirements: df, awk.

set -euo pipefail

min_free=${RMA_DISK_MIN_FREE_PERCENT:-10}

case "$min_free" in
    ''|*[!0-9]*)
        echo "disk-space-check: RMA_DISK_MIN_FREE_PERCENT must be a whole percent, got '$min_free'" >&2
        exit 2
        ;;
esac

if [ "$min_free" -lt 1 ] || [ "$min_free" -gt 99 ]; then
    echo "disk-space-check: RMA_DISK_MIN_FREE_PERCENT must be between 1 and 99, got '$min_free'" >&2
    exit 2
fi

max_used=$((100 - min_free))
IFS=':' read -r -a paths <<< "${RMA_DISK_PATHS:-/var/lib/docker/volumes:/var/backups/aienabledrma:/srv/aienabledrma}"

checked=0
failures=0

for path in "${paths[@]}"; do
    [ -n "$path" ] || continue

    if [ ! -d "$path" ]; then
        echo "disk-space-check: $path does not exist on this host" >&2
        failures=$((failures + 1))
        continue
    fi

    row=$(df -Pk "$path" 2>/dev/null | awk 'NR==2 { gsub(/%/, "", $5); print $5 " " $6 }') || row=""

    if [ -z "$row" ]; then
        echo "disk-space-check: df could not read $path" >&2
        failures=$((failures + 1))
        continue
    fi

    used=${row%% *}
    mount=${row#* }

    case "$used" in
        ''|*[!0-9]*)
            echo "disk-space-check: df reported an unreadable use percent for $path: '$used'" >&2
            failures=$((failures + 1))
            continue
            ;;
    esac

    checked=$((checked + 1))

    if [ "$used" -gt "$max_used" ]; then
        echo "disk-space-check: $path ($mount) is ${used}% used; $((100 - used))% free is under the ${min_free}% limit" >&2
        failures=$((failures + 1))
    else
        echo "disk-space-check: $path ($mount) is ${used}% used, within the ${max_used}% limit"
    fi
done

if [ "$failures" -ne 0 ]; then
    echo "disk-space-check: ${failures} path(s) are near full or could not be read" >&2
    exit 1
fi

if [ "$checked" -eq 0 ]; then
    echo "disk-space-check: no path was checked" >&2
    exit 2
fi

echo "disk-space-check: $checked path(s) have at least ${min_free}% free"
