#!/usr/bin/env bash
#
# Append the ready progress.md entry from a saved local owner drill log after the drill reported
# success. The log is the output of scripts/local-owner-drill.sh (default drill.log). The helper
# refuses a log that has no successful drill entry, checks that every drill line in the entry is
# a handover drill with a fresh pass under the same rules as scripts/handover-status.sh, and
# checks the entry on a temporary copy before progress.md changes.
#
# Usage:
#   scripts/local-owner-drill.sh > drill.log 2>&1
#   scripts/record-drill-pass.sh
#   scripts/record-drill-pass.sh --log drill.log --progress progress.md
#   scripts/record-drill-pass.sh --log - < drill.log
#
# Options:
#   --log <file>        drill output to read, default drill.log. Use - for standard input.
#   --progress <file>   progress log to append, default progress.md
#
# Exit: 0 when the entry is appended; 1 when the log has no successful drill entry, the entry date
# is stale or the new entry would not be listed as a pass (progress.md is unchanged); 2 for bad
# usage, a missing log or progress file, or an entry with an unexpected line.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"

LOG=drill.log
PROGRESS=progress.md
MAX_AGE_DAYS=30

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --log) [ "$#" -ge 2 ] || usage 2; LOG=$2; shift 2 ;;
        --progress) [ "$#" -ge 2 ] || usage 2; PROGRESS=$2; shift 2 ;;
        -h|--help) usage 0 ;;
        -*) echo "record-drill-pass: unknown option $1" >&2; usage 2 ;;
        *) echo "record-drill-pass: unexpected argument $1" >&2; usage 2 ;;
    esac
done

if [ "$LOG" = - ]; then
    log_text=$(cat)
else
    [ -f "$LOG" ] || { echo "record-drill-pass: $LOG does not exist" >&2; exit 2; }
    log_text=$(cat "$LOG")
fi
[ -f "$PROGRESS" ] || { echo "record-drill-pass: $PROGRESS does not exist" >&2; exit 2; }

if ! printf '%s\n' "$log_text" | tr -d '\r' | awk '
    /^all requested local owner drill checks passed$/ { ok = NR }
    /^Record this pass in progress\.md:$/ { marker = NR }
    END { exit (ok > 0 && marker > ok) ? 0 : 1 }
'; then
    echo "record-drill-pass: $LOG has no successful drill entry ('all requested local owner drill checks passed' followed by the ready entry); $PROGRESS is unchanged" >&2
    exit 1
fi

entry=$(printf '%s\n' "$log_text" | tr -d '\r' | awk '
    /^Record this pass in progress\.md:$/ { found = 1; next }
    found { lines[++n] = $0 }
    END {
        first = 1
        while (first <= n && lines[first] ~ /^[[:space:]]*$/) first++
        last = n
        while (last >= first && lines[last] ~ /^[[:space:]]*$/) last--
        for (i = first; i <= last; i++) print lines[i]
    }')

if [ -z "$entry" ]; then
    echo "record-drill-pass: $LOG has no ready progress.md entry; $PROGRESS is unchanged" >&2
    exit 2
fi

heading=${entry%%$'\n'*}
if ! [[ "$heading" =~ ^###\ [0-9]{4}-[0-9]{2}-[0-9]{2}\ \(local\ owner\ drill\ passed\)$ ]]; then
    echo "record-drill-pass: the entry heading must be '### YYYY-MM-DD (local owner drill passed)'; $PROGRESS is unchanged" >&2
    exit 2
fi

entry_date=${heading#\#\#\# }
entry_date=${entry_date%% *}
handover_date_to_epoch "$entry_date" >/dev/null \
    || { echo "record-drill-pass: the entry date '$entry_date' is not a valid day; $PROGRESS is unchanged" >&2; exit 2; }

drills=()
while IFS= read -r line; do
    [ -n "$line" ] || continue
    if [ "$line" = "$heading" ]; then
        continue
    fi
    if ! [[ "$line" =~ ^-\ \`(scripts/[a-z0-9-]+\.sh)\`\ passed ]]; then
        echo "record-drill-pass: unexpected line in the drill entry: '$line'; $PROGRESS is unchanged" >&2
        exit 2
    fi
    named=${BASH_REMATCH[1]}
    known=0
    for drill in "${HANDOVER_DRILLS[@]}"; do
        if [ "$drill" = "$named" ]; then
            known=1
            break
        fi
    done
    if [ "$known" = 0 ]; then
        echo "record-drill-pass: the entry names $named, which is not a handover drill; $PROGRESS is unchanged" >&2
        exit 2
    fi
    drills+=("$named")
done <<<"$entry"

if [ "${#drills[@]}" -eq 0 ]; then
    echo "record-drill-pass: the entry names no handover drill; $PROGRESS is unchanged" >&2
    exit 2
fi

today=$(date -u +%F)
today_epoch=$(handover_date_to_epoch "$today")
reason=$(handover_pass_stale_reason "$heading" "$today_epoch" "$MAX_AGE_DAYS")
if [ -n "$reason" ]; then
    echo "record-drill-pass: the entry is stale ($reason); rerun scripts/local-owner-drill.sh and record the new log; $PROGRESS is unchanged" >&2
    exit 1
fi

candidate=$(mktemp "${TMPDIR:-/tmp}/record-drill-pass.XXXXXX")
trap 'rm -f "$candidate"' EXIT
cp "$PROGRESS" "$candidate"
if [ -s "$candidate" ] && [ -n "$(tail -c 1 "$candidate")" ]; then
    printf '\n' >>"$candidate"
fi
printf '\n%s\n' "$entry" >>"$candidate"

for drill in "${drills[@]}"; do
    latest=$(handover_latest_pass_heading "$candidate" "$drill")
    if [ "$latest" != "$heading" ]; then
        echo "record-drill-pass: the entry would not list $drill as passed; $PROGRESS is unchanged" >&2
        exit 1
    fi
done

if [ -s "$PROGRESS" ] && [ -n "$(tail -c 1 "$PROGRESS")" ]; then
    printf '\n' >>"$PROGRESS"
fi
printf '\n%s\n' "$entry" >>"$PROGRESS"

printf 'Recorded the local drill pass in %s:\n\n%s\n\nscripts/handover-status.sh lists %d drill pass(es) from this entry.\n' \
    "$PROGRESS" "$entry" "${#drills[@]}"
