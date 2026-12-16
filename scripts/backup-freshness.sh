#!/usr/bin/env bash
#
# Check that the off-host backup destination holds a recent encrypted dump. A systemd timer runs
# this after the nightly backup; a non-zero exit triggers the failure alert through `OnFailure`.
#
# `scripts/backup.sh` fails when it cannot upload. This check answers the other question: whether
# the destination actually has a new object. A disabled timer, a host that never booted or a backup
# that silently skipped every night has no failed unit to read, only an old object.
#
# Environment (same names as scripts/backup.sh):
#   BACKUP_REMOTE          required. The rclone destination to list.
#   BACKUP_MAX_AGE_HOURS   maximum age of the newest object, default 26.
#   BACKUP_FRESHNESS_NOW_EPOCH  optional; clock override for tests, seconds since the epoch.
#
# Requirements: docker, and the same rclone config scripts/backup.sh reads.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

MAX_AGE_HOURS=${BACKUP_MAX_AGE_HOURS:-26}

case "$MAX_AGE_HOURS" in
    ''|*[!0-9]*)
        echo "backup-freshness: BACKUP_MAX_AGE_HOURS must be a whole number of hours, got '$MAX_AGE_HOURS'" >&2
        exit 2
        ;;
esac

if [ "$MAX_AGE_HOURS" -lt 1 ]; then
    echo "backup-freshness: BACKUP_MAX_AGE_HOURS must be at least 1, got '$MAX_AGE_HOURS'" >&2
    exit 2
fi

command -v date >/dev/null 2>&1 || { echo "backup-freshness: date is required" >&2; exit 1; }

if ! listing=$(bash ./scripts/backup.sh list); then
    echo "backup-freshness: could not list backups at the destination" >&2
    exit 1
fi

newest=$(printf '%s\n' "$listing" | sed '/^$/d' | tail -n 1)

if [ -z "$newest" ]; then
    echo "backup-freshness: no encrypted backup is listed at the destination" >&2
    exit 1
fi

base=${newest##*/}

if [[ ! "$base" =~ ^rma-([0-9]{8})T([0-9]{6})Z\.dump\.enc$ ]]; then
    echo "backup-freshness: newest object '$base' is not a named encrypted backup" >&2
    exit 1
fi

day=${BASH_REMATCH[1]}
clock=${BASH_REMATCH[2]}
stamp="${day:0:4}-${day:4:2}-${day:6:2} ${clock:0:2}:${clock:2:2}:${clock:4:2}"

if ! newest_epoch=$(date -u -d "$stamp" +%s 2>/dev/null); then
    echo "backup-freshness: could not read the timestamp in '$base'" >&2
    exit 1
fi

now=${BACKUP_FRESHNESS_NOW_EPOCH:-$(date -u +%s)}
age=$((now - newest_epoch))

if [ "$age" -lt 0 ]; then
    echo "backup-freshness: newest backup '$base' is dated in the future" >&2
    exit 1
fi

max_age_seconds=$((MAX_AGE_HOURS * 3600))

if [ "$age" -gt "$max_age_seconds" ]; then
    echo "backup-freshness: newest backup '$base' is $((age / 3600)) hour(s) old, over the ${MAX_AGE_HOURS}-hour limit" >&2
    exit 1
fi

echo "backup-freshness: newest backup '$base' is $((age / 3600)) hour(s) old, within the ${MAX_AGE_HOURS}-hour limit"
