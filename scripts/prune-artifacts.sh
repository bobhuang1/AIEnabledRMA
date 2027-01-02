#!/usr/bin/env bash
#
# Lists or deletes old gate logs under artifacts/. A log is kept when it is one of the newest KEEP
# (default 10) or when progress.md names it, so the evidence the log records stays readable.
#
# Usage:
#   scripts/prune-artifacts.sh              # list what would be removed
#   scripts/prune-artifacts.sh --delete     # remove them
#
# Environment:
#   KEEP  number of newest gate logs to keep, default 10

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

KEEP=${KEEP:-10}
DELETE=0
if [ "${1:-}" = "--delete" ]; then
    DELETE=1
elif [ -n "${1:-}" ]; then
    printf 'usage: scripts/prune-artifacts.sh [--delete]\n' >&2
    exit 2
fi

case "$KEEP" in
    ''|*[!0-9]*) printf 'prune-artifacts: KEEP must be a non-negative integer; got %s\n' "$KEEP" >&2; exit 2 ;;
esac

shopt -s nullglob
logs=(artifacts/verify-all-*.log)
shopt -u nullglob

if [ "${#logs[@]}" -eq 0 ]; then
    printf 'prune-artifacts: no gate logs under artifacts/\n'
    exit 0
fi

# Newest first, by modification time.
mapfile -t ordered < <(ls -1t -- "${logs[@]}" 2>/dev/null || true)

kept=0
removed=0
index=0
for log in "${ordered[@]}"; do
    index=$((index + 1))
    base=${log##*/}

    if [ "$index" -le "$KEEP" ] || grep -qF -- "$base" progress.md 2>/dev/null; then
        kept=$((kept + 1))
        continue
    fi

    if [ "$DELETE" -eq 1 ]; then
        rm -f -- "$log"
        printf 'removed %s\n' "$log"
    else
        printf 'would remove %s\n' "$log"
    fi
    removed=$((removed + 1))
done

if [ "$DELETE" -eq 1 ]; then
    printf 'prune-artifacts: removed %s, kept %s\n' "$removed" "$kept"
else
    printf 'prune-artifacts: would remove %s, keep %s (use --delete to remove)\n' "$removed" "$kept"
fi
