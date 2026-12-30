#!/usr/bin/env bash
#
# Print the owner handover report: each closed owner check with its closing date and proof, each
# open check with its value state, and the latest recorded pass for each local drill. With
# --record, append one "owner handover complete" entry to progress.md when every check is closed
# and every local drill has a fresh pass. It is read-only without --record and never prints a
# secret value.
#
# Usage:
#   scripts/handover-report.sh
#   scripts/handover-report.sh --env-file prod.env --progress progress.md
#   scripts/handover-report.sh --fast            # value shapes only
#   scripts/handover-report.sh --today 2026-12-22
#   scripts/handover-report.sh --since 2026-12-15   # only checks closed on or after that day
#   scripts/handover-report.sh --record          # append the final record when ready
#
# Options:
#   --env-file <file>    env file for the open check value state, default prod.env
#   --progress <file>    progress log to read and append, default progress.md
#   --fast               check value shapes only: skip the corpus review and the Dataverse validator
#   --today <YYYY-MM-DD> the UTC day used for the pass age check and the record, default today
#   --since <YYYY-MM-DD> show only owner checks closed on or after that day; a closure with no
#                        valid heading date stays shown; not with --record
#   --record             append the final record to progress.md when handover is ready; exit 1
#                        and leave progress.md unchanged when it is not
#
# Exit: 0 when the report is printed (with --record: when the record is appended or already
# present for this day); 1 with --record when a check is open, a drill has no record or a pass is
# stale; 2 for bad usage, a missing progress file, a bad day or --since with --record.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"

PROGRESS=progress.md
ENV_FILE=prod.env
MAX_AGE_DAYS=30
FAST=0
RECORD=0
SINCE=""
TODAY=$(date -u +%F)

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file) [ "$#" -ge 2 ] || usage 2; ENV_FILE=$2; shift 2 ;;
        --progress) [ "$#" -ge 2 ] || usage 2; PROGRESS=$2; shift 2 ;;
        --fast) FAST=1; shift ;;
        --record) RECORD=1; shift ;;
        --since) [ "$#" -ge 2 ] || usage 2; SINCE=$2; shift 2 ;;
        --today) [ "$#" -ge 2 ] || usage 2; TODAY=$2; shift 2 ;;
        -h|--help) usage 0 ;;
        *) echo "handover-report: unknown option $1" >&2; usage 2 ;;
    esac
done

[ -f "$PROGRESS" ] || { echo "handover-report: $PROGRESS does not exist" >&2; exit 2; }
[[ "$TODAY" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] \
    || { echo "handover-report: --today must be YYYY-MM-DD" >&2; exit 2; }
TODAY_EPOCH=$(handover_date_to_epoch "$TODAY") \
    || { echo "handover-report: --today $TODAY is not a valid day" >&2; exit 2; }
SINCE_EPOCH=""
if [ -n "$SINCE" ]; then
    [[ "$SINCE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] \
        || { echo "handover-report: --since must be YYYY-MM-DD" >&2; exit 2; }
    SINCE_EPOCH=$(handover_date_to_epoch "$SINCE") \
        || { echo "handover-report: --since $SINCE is not a valid day" >&2; exit 2; }
fi
if [ -n "$SINCE" ] && [ "$RECORD" = 1 ]; then
    echo "handover-report: --since cannot be combined with --record" >&2
    exit 2
fi

state_args=(--state --env-file "$ENV_FILE")
if [ "$FAST" = 1 ]; then
    state_args+=(--fast)
fi
value_states=$(bash scripts/owner-checklist.sh "${state_args[@]}")

report=()
check_sections=()
open_checks=0
set_values=0
hidden_closed=0
undated_closed=0
while IFS= read -r title; do
    title=${title%$'\r'}
    [ -n "$title" ] || continue
    number=${title%%.*}
    state=$(printf '%s\n' "$value_states" | awk -v n="$number" '$1 == n { print $2 }')
    closed=$(handover_latest_closed_heading "$PROGRESS" "$number")
    if [ -n "$closed" ]; then
        if [ -n "$SINCE" ]; then
            closed_date=$(handover_heading_date "$closed")
            if [ -z "$closed_date" ]; then
                undated_closed=$((undated_closed + 1))
            else
                closed_epoch=$(handover_date_to_epoch "$closed_date") || closed_epoch=""
                if [ -z "$closed_epoch" ] || [ "$closed_epoch" -lt "$SINCE_EPOCH" ]; then
                    hidden_closed=$((hidden_closed + 1))
                    continue
                fi
            fi
        fi
        proof=$(handover_closed_proof "$PROGRESS" "$number")
        check_sections+=("### $title - closed" "" "- Closed: ${closed#\#\#\# }" "- Proof: ${proof:-see $PROGRESS}" "")
    else
        open_checks=$((open_checks + 1))
        if [ "$state" = SET ]; then
            set_values=$((set_values + 1))
            value=set
        else
            value=missing
        fi
        check_sections+=("### $title - open" "" "- Values: $value" "")
    fi
done < <(handover_owner_check_titles)

drill_rows=()
recorded=0
stale=0
missing=0
for drill in "${HANDOVER_DRILLS[@]}"; do
    heading=$(handover_latest_pass_heading "$PROGRESS" "$drill")
    if [ -n "$heading" ]; then
        recorded=$((recorded + 1))
        label=${heading#\#\#\# }
        reason=$(handover_pass_stale_reason "$heading" "$TODAY_EPOCH" "$MAX_AGE_DAYS")
        if [ -n "$reason" ]; then
            stale=$((stale + 1))
            drill_rows+=("| \`$drill\` | stale | $label ($reason) |")
        else
            drill_rows+=("| \`$drill\` | passed | $label |")
        fi
    else
        missing=$((missing + 1))
        drill_rows+=("| \`$drill\` | no record | |")
    fi
done

ready=false
if [ "$open_checks" -eq 0 ] && [ "$missing" -eq 0 ] && [ "$stale" -eq 0 ]; then
    ready=true
fi

report+=("# Owner handover report ($TODAY)" "")
if [ "$ready" = true ]; then
    report+=("Status: ready - every owner check is closed and every local drill has a fresh recorded pass." "")
else
    report+=("Status: not ready - $open_checks owner check(s) open ($set_values with values set), $missing local drill(s) with no record, $stale stale pass(es)." "")
fi
if [ -n "$SINCE" ]; then
    report+=("Owner checks closed before $SINCE are hidden (closed earlier: $hidden_closed)." "")
    if [ "$undated_closed" -gt 0 ]; then
        report+=("Closures with no valid heading date are shown ($undated_closed)." "")
    fi
fi
report+=("## Owner checks" "")
report+=("${check_sections[@]}")
report+=("## Local drills" "" "| Drill | State | Recorded |" "|---|---|---|")
report+=("${drill_rows[@]}")
printf '%s\n' "${report[@]}"

if [ "$RECORD" = 1 ]; then
    if [ "$ready" != true ]; then
        printf 'handover-report: not ready: %d owner check(s) open, %d local drill(s) with no record, %d stale pass(es); %s is unchanged.\n' \
            "$open_checks" "$missing" "$stale" "$PROGRESS" >&2
        exit 1
    fi

    record_heading="### $TODAY (owner handover complete)"
    if tr -d '\r' < "$PROGRESS" | grep -Fqx -- "$record_heading"; then
        printf '\nThe final handover record for %s is already in %s.\n' "$TODAY" "$PROGRESS"
        exit 0
    fi

    if [ -s "$PROGRESS" ] && [ -n "$(tail -c 1 "$PROGRESS")" ]; then
        printf '\n' >>"$PROGRESS"
    fi
    total_checks=$(handover_owner_check_titles | awk 'NF { count++ } END { print count + 0 }')
    printf '\n%s\n\n- All %d owner checks are closed in %s.\n- All %d local drills have a fresh recorded pass (date, limit %s days).\n- The report above lists the closing proof of each check.\n' \
        "$record_heading" "$total_checks" "$PROGRESS" "${#HANDOVER_DRILLS[@]}" "$MAX_AGE_DAYS" >>"$PROGRESS"
    printf '\nAppended the final handover record to %s:\n\n%s\n' "$PROGRESS" "$record_heading"
fi
