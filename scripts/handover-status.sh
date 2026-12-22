#!/usr/bin/env bash
#
# Show the owner handover state in one view: for each of the six owner checks, whether it is
# closed in progress.md or still open and whether its values are set or missing, plus the latest
# recorded pass for each local drill. It is read-only and never prints a secret value.
#
# A check counts as closed when progress.md has a "###" heading whose body says "Owner check <n>
# closed". Values come from scripts/owner-checklist.sh for the same env file. A drill counts as a
# pass only when its script name and "passed" are in the same sentence of the heading body. A pass
# whose heading date is older than 30 days, has no valid date or is in the future is marked stale.
#
# Usage:
#   scripts/handover-status.sh
#   scripts/handover-status.sh --env-file deploy/prod.env.example --progress progress.md
#   scripts/handover-status.sh --fast              # value shapes only, no corpus review or Dataverse validator
#   scripts/handover-status.sh --closed-only       # only each check's closed or open record
#   scripts/handover-status.sh --closed-only --strict   # exit 1 while any check is open
#   scripts/handover-status.sh --strict            # exit 1 while handover is not ready
#
# Options:
#   --env-file <file>   env file for the value state, default prod.env
#   --progress <file>   progress log to read, default progress.md
#   --fast              check value shapes only: skip the corpus review and the Dataverse validator
#   --closed-only       print only each check's closed or open record; skip values and drills
#   --strict            exit 1 while a check is open, a drill has no record or a pass is stale;
#                       with --closed-only, exit 1 while any check is open
#
# Exit: 0 when the summary is printed (with --strict: when nothing is open, missing or stale);
# 1 with --strict when handover is not ready; 2 for a missing progress file or a bad option.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROGRESS=progress.md
ENV_FILE=prod.env
MAX_AGE_DAYS=30
STRICT=0
FAST=0
CLOSED_ONLY=0
while [ "$#" -gt 0 ]; do
    case "$1" in
        --progress) [ "$#" -ge 2 ] || { echo "handover-status: --progress needs a file" >&2; exit 2; }; PROGRESS=$2; shift 2 ;;
        --env-file) [ "$#" -ge 2 ] || { echo "handover-status: --env-file needs a file" >&2; exit 2; }; ENV_FILE=$2; shift 2 ;;
        --fast) FAST=1; shift ;;
        --closed-only) CLOSED_ONLY=1; shift ;;
        --strict) STRICT=1; shift ;;
        -h|--help) sed -n '2,/^$/p' "$0"; exit 0 ;;
        *) echo "handover-status: unknown option $1" >&2; exit 2 ;;
    esac
done

[ -f "$PROGRESS" ] || { echo "handover-status: $PROGRESS does not exist" >&2; exit 2; }

TODAY_EPOCH=$(date -u -d "$(date -u +%F)" +%s)

. "$REPO_ROOT/scripts/handover-lib.sh"

owner_check_titles() {
    awk '
        /^## Owner handover/ { inside=1; next }
        inside && /^## / { exit }
        inside && /^### [1-6]\. / { sub(/^### /, ""); print }
    ' docs/operations.md
}

print_owner_checks() {
    local with_values=$1 title number closed value_state
    while IFS= read -r title; do
        title=${title%$'\r'}
        [ -n "$title" ] || continue
        number=${title%%.*}
        closed=$(handover_latest_closed_heading "$PROGRESS" "$number")
        if [ -n "$closed" ]; then
            printf '  closed %s  (%s)\n' "$title" "${closed#\#\#\# }"
            continue
        fi
        open_checks=$((open_checks + 1))
        if [ "$with_values" = 0 ]; then
            printf '  open   %s\n' "$title"
            continue
        fi
        value_state=$(printf '%s\n' "$value_states" | awk -v n="$number" '$1 == n { print $2 }')
        if [ "$value_state" = SET ]; then
            printf '  open   %s  (values set)\n' "$title"
            set_values=$((set_values + 1))
        else
            printf '  open   %s  (values missing)\n' "$title"
        fi
    done < <(owner_check_titles)
}

printf 'Owner checks (docs/operations.md#owner-handover):\n'
open_checks=0
set_values=0
value_states=""
if [ "$CLOSED_ONLY" = 1 ]; then
    print_owner_checks 0
    if [ "$STRICT" = 1 ] && [ "$open_checks" -gt 0 ]; then
        printf 'handover-status: not ready: %d owner check(s) open.\n' "$open_checks" >&2
        exit 1
    fi
    exit 0
fi

state_args=(--state --env-file "$ENV_FILE")
if [ "$FAST" = 1 ]; then
    state_args+=(--fast)
fi
value_states=$(bash scripts/owner-checklist.sh "${state_args[@]}")

print_owner_checks 1

printf '\nLocal drills (latest recorded pass in %s):\n' "$PROGRESS"
recorded=0
stale=0
missing=0
for drill in "${HANDOVER_DRILLS[@]}"; do
    heading=$(handover_latest_pass_heading "$PROGRESS" "$drill")
    if [ -n "$heading" ]; then
        recorded=$((recorded + 1))
        label=${heading#\#\#\# }
        heading_date=${label%% *}
        age_days=""
        stale_reason=""
        if [[ "$heading_date" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] \
            && heading_epoch=$(date -u -d "$heading_date" +%s 2>/dev/null); then
            age_days=$(( (TODAY_EPOCH - heading_epoch) / 86400 ))
        fi
        if [ -z "$age_days" ]; then
            stale_reason="undated or invalid heading date"
        elif [ "$age_days" -lt 0 ]; then
            stale_reason="future heading date"
        elif [ "$age_days" -gt "$MAX_AGE_DAYS" ]; then
            stale_reason="${age_days} day(s) old, limit ${MAX_AGE_DAYS}"
        fi
        if [ -n "$stale_reason" ]; then
            printf '  stale      %s  (%s; %s)\n' "$drill" "$label" "$stale_reason"
            stale=$((stale + 1))
        else
            printf '  passed     %s  (%s)\n' "$drill" "$label"
        fi
    else
        printf '  no record  %s\n' "$drill"
        missing=$((missing + 1))
    fi
done

printf '\n%d owner check(s) open (%d with values set); %d of %d local drills have a recorded pass.\n' \
    "$open_checks" "$set_values" "$recorded" "${#HANDOVER_DRILLS[@]}"
if [ "$stale" -gt 0 ]; then
    printf 'warning: %d local drill pass(es) are stale (older than %s day(s), undated or in the future); rerun the drill and record the new pass.\n' \
        "$stale" "$MAX_AGE_DAYS"
fi

if [ "$STRICT" = 1 ] && { [ "$open_checks" -gt 0 ] || [ "$missing" -gt 0 ] || [ "$stale" -gt 0 ]; }; then
    printf 'handover-status: not ready: %d owner check(s) open, %d local drill(s) with no record, %d stale pass(es).\n' \
        "$open_checks" "$missing" "$stale" >&2
    exit 1
fi
