#!/usr/bin/env bash
#
# Show the owner handover state in one view: for each owner check, whether it is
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
#   scripts/handover-status.sh --format json       # one JSON object instead of the text view
#   scripts/handover-status.sh --today 2026-12-22  # pin the UTC day used for the pass age check
#   scripts/handover-status.sh --next             # the first open check and the command to run it;
#                                                 # not with --closed-only, --format json or --strict
#   scripts/handover-status.sh --email            # a plain-text email draft of the still-open checks;
#                                                 # not with --next, --closed-only, --format json or --strict
#
# Options:
#   --env-file <file>    env file for the value state, default prod.env
#   --progress <file>    progress log to read, default progress.md
#   --fast               check value shapes only: skip the corpus review and the Dataverse validator
#   --closed-only        print only each check's closed or open record; skip values and drills
#   --strict             exit 1 while a check is open, a drill has no record or a pass is stale;
#                        with --closed-only, exit 1 while any check is open
#   --format <text|json> output format, default text. JSON prints the same data as one object;
#                        with --closed-only it holds the owner checks only
#   --today <YYYY-MM-DD> the UTC day used for the pass age check, default today
#   --next               print the first open check, its value state and the command to run it;
#                        exits 0 even when checks are open; not with --closed-only, --format json
#                        or --strict
#   --email              print a plain-text email draft of the still-open checks and their value
#                        state, with no Markdown links or backticks; exits 0 when every check is
#                        closed; not with --next, --closed-only, --format json or --strict
#
# Exit: 0 when the summary is printed (with --strict: when nothing is open, missing or stale);
# 1 with --strict when handover is not ready; 2 for a missing progress file, a bad option, a bad
# day, missing perl for --format json, --next with --closed-only, --format json or --strict, or
# --email with --next, --closed-only, --format json or --strict.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"

PROGRESS=progress.md
ENV_FILE=prod.env
MAX_AGE_DAYS=30
STRICT=0
FAST=0
CLOSED_ONLY=0
FORMAT=text
NEXT=0
EMAIL=0
TODAY=$(date -u +%F)
while [ "$#" -gt 0 ]; do
    case "$1" in
        --progress) [ "$#" -ge 2 ] || { echo "handover-status: --progress needs a file" >&2; exit 2; }; PROGRESS=$2; shift 2 ;;
        --env-file) [ "$#" -ge 2 ] || { echo "handover-status: --env-file needs a file" >&2; exit 2; }; ENV_FILE=$2; shift 2 ;;
        --fast) FAST=1; shift ;;
        --closed-only) CLOSED_ONLY=1; shift ;;
        --next) NEXT=1; shift ;;
        --email) EMAIL=1; shift ;;
        --strict) STRICT=1; shift ;;
        --format)
            [ "$#" -ge 2 ] || { echo "handover-status: --format needs text or json" >&2; exit 2; }
            case "$2" in
                text|json) FORMAT=$2 ;;
                *) echo "handover-status: --format must be text or json" >&2; exit 2 ;;
            esac
            shift 2
            ;;
        --today) [ "$#" -ge 2 ] || { echo "handover-status: --today needs a YYYY-MM-DD day" >&2; exit 2; }; TODAY=$2; shift 2 ;;
        -h|--help) sed -n '2,/^$/p' "$0"; exit 0 ;;
        *) echo "handover-status: unknown option $1" >&2; exit 2 ;;
    esac
done

[ -f "$PROGRESS" ] || { echo "handover-status: $PROGRESS does not exist" >&2; exit 2; }

[[ "$TODAY" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] \
    || { echo "handover-status: --today must be YYYY-MM-DD" >&2; exit 2; }
TODAY_EPOCH=$(handover_date_to_epoch "$TODAY") \
    || { echo "handover-status: --today $TODAY is not a valid day" >&2; exit 2; }

if [ "$NEXT" = 1 ] && { [ "$CLOSED_ONLY" = 1 ] || [ "$FORMAT" = json ] || [ "$STRICT" = 1 ]; }; then
    echo "handover-status: --next cannot be combined with --closed-only, --format json or --strict" >&2
    exit 2
fi

if [ "$EMAIL" = 1 ] && { [ "$NEXT" = 1 ] || [ "$CLOSED_ONLY" = 1 ] || [ "$FORMAT" = json ] || [ "$STRICT" = 1 ]; }; then
    echo "handover-status: --email cannot be combined with --next, --closed-only, --format json or --strict" >&2
    exit 2
fi

# Print one JSON string. perl JSON::PP owns the escaping, as in scripts/nightly-alert.sh; bash
# pattern replacement does not double backslashes on every bash, including Git Bash.
json_escape() {
    JSON_TEXT=$1 perl -MJSON::PP -e '
        my $text = $ENV{JSON_TEXT} // "";
        print JSON::PP->new->encode($text);
    '
}

json_string_or_null() {
    if [ -z "${1:-}" ]; then
        printf 'null'
    else
        json_escape "$1"
    fi
}

value_states=""
if [ "$CLOSED_ONLY" = 0 ]; then
    state_args=(--state --env-file "$ENV_FILE")
    if [ "$FAST" = 1 ]; then
        state_args+=(--fast)
    fi
    value_states=$(bash scripts/owner-checklist.sh "${state_args[@]}")
fi

check_numbers=()
check_titles=()
check_closed=()
check_values=()
open_checks=0
set_values=0
total_checks=$(handover_owner_check_count)
titles=$(handover_owner_check_titles)
while IFS= read -r title; do
    title=${title%$'\r'}
    [ -n "$title" ] || continue
    number=${title%%.*}
    closed=$(handover_latest_closed_heading "$PROGRESS" "$number")
    state=""
    if [ "$CLOSED_ONLY" = 0 ]; then
        state=$(printf '%s\n' "$value_states" | awk -v n="$number" '$1 == n { print $2 }')
    fi
    check_numbers+=("$number")
    check_titles+=("$title")
    check_closed+=("$closed")
    check_values+=("$state")
    if [ -z "$closed" ]; then
        open_checks=$((open_checks + 1))
        if [ "$state" = SET ]; then
            set_values=$((set_values + 1))
        fi
    fi
done <<< "$titles"

if [ "$NEXT" = 1 ]; then
    next_index=""
    for i in "${!check_numbers[@]}"; do
        if [ -z "${check_closed[$i]}" ]; then
            next_index=$i
            break
        fi
    done
    if [ -z "$next_index" ]; then
        printf 'All %d owner checks are closed.\n' "$total_checks"
    else
        if [ "${check_values[$next_index]}" = SET ]; then
            label="values set"
        else
            label="values missing"
        fi
        printf 'Next owner check: %s (%s)\n' "${check_titles[$next_index]}" "$label"
        printf 'Run: scripts/owner-checklist.sh --only %s --env-file %s\n' "${check_numbers[$next_index]}" "$ENV_FILE"
    fi
    exit 0
fi

if [ "$EMAIL" = 1 ]; then
    open_lines=()
    for i in "${!check_numbers[@]}"; do
        [ -z "${check_closed[$i]}" ] || continue
        if [ "${check_values[$i]}" = SET ]; then
            label="values set"
        else
            label="values missing"
        fi
        open_lines+=("${check_titles[$i]} ($label)")
    done

    if [ "${#open_lines[@]}" -eq 0 ]; then
        printf 'All %d owner checks are closed. No reply is needed.\n' "$total_checks"
        exit 0
    fi

    printf 'Subject: AIEnabledRMA owner handover: checks need your input\n\n'
    printf 'Hello,\n\n'
    printf 'We are ready for the owner handover of AIEnabledRMA. These checks are still open:\n\n'
    printf '%s\n' "${open_lines[@]}"
    printf '\nEach check needs a value or an account that only you can supply. The full request, exact\n'
    printf 'value forms and closing proof for each check are in docs/operations.md, section "Owner\n'
    printf 'handover".\n\n'
    printf 'Do not send secrets by email. Put secrets in prod.env on the Linux host, the alert webhook in\n'
    printf '/etc/aienabledrma/alert.env, or the secret store. Send only plain values by email.\n\n'
    printf 'Please reply to every check that is still open. In your reply, say where each secret is stored and which\n'
    printf 'values are plain replies.\n'
    exit 0
fi

drill_scripts=()
drill_states=()
drill_headings=()
drill_reasons=()
recorded=0
stale=0
missing=0
if [ "$CLOSED_ONLY" = 0 ]; then
    for drill in "${HANDOVER_DRILLS[@]}"; do
        heading=$(handover_latest_pass_heading "$PROGRESS" "$drill")
        state=missing
        reason=""
        if [ -n "$heading" ]; then
            recorded=$((recorded + 1))
            reason=$(handover_pass_stale_reason "$heading" "$TODAY_EPOCH" "$MAX_AGE_DAYS")
            if [ -n "$reason" ]; then
                state=stale
                stale=$((stale + 1))
            else
                state=passed
            fi
        else
            heading=""
            missing=$((missing + 1))
        fi
        drill_scripts+=("$drill")
        drill_states+=("$state")
        drill_headings+=("$heading")
        drill_reasons+=("$reason")
    done
fi

ready=false
if [ "$open_checks" -eq 0 ]; then
    if [ "$CLOSED_ONLY" = 1 ] || { [ "$missing" -eq 0 ] && [ "$stale" -eq 0 ]; }; then
        ready=true
    fi
fi

if [ "$FORMAT" = json ]; then
    command -v perl >/dev/null 2>&1 \
        || { echo "handover-status: perl is required for --format json" >&2; exit 2; }
    printf '{\n'
    printf '  "ready": %s,\n' "$ready"
    printf '  "today": %s,\n' "$(json_escape "$TODAY")"
    printf '  "max_age_days": %s,\n' "$MAX_AGE_DAYS"
    printf '  "progress": %s,\n' "$(json_escape "$PROGRESS")"
    printf '  "open_checks": %s,\n' "$open_checks"
    if [ "$CLOSED_ONLY" = 1 ]; then
        printf '  "set_values": null,\n'
    else
        printf '  "set_values": %s,\n' "$set_values"
    fi
    printf '  "owner_checks": [\n'
    count=${#check_numbers[@]}
    for i in "${!check_numbers[@]}"; do
        number=${check_numbers[$i]}
        closed=${check_closed[$i]}
        if [ -n "$closed" ]; then
            closed_json=true
            closed_label=$(json_string_or_null "${closed#\#\#\# }")
            proof=$(handover_closed_proof "$PROGRESS" "$number")
            proof_json=$(json_string_or_null "$proof")
        else
            closed_json=false
            closed_label=null
            proof_json=null
        fi
        state_json=null
        if [ -n "${check_values[$i]}" ]; then
            case "${check_values[$i]}" in
                SET) state_json='"set"' ;;
                *) state_json='"missing"' ;;
            esac
        fi
        sep=","
        [ "$i" -lt $((count - 1)) ] || sep=""
        printf '    {"number": %s, "title": %s, "closed": %s, "closed_heading": %s, "closed_proof": %s, "values": %s}%s\n' \
            "$number" "$(json_escape "${check_titles[$i]}")" "$closed_json" "$closed_label" "$proof_json" "$state_json" "$sep"
    done
    printf '  ],\n'
    if [ "$CLOSED_ONLY" = 1 ]; then
        printf '  "recorded_drills": null,\n'
        printf '  "stale_drills": null,\n'
        printf '  "missing_drills": null,\n'
        printf '  "local_drills": null\n'
    else
        printf '  "recorded_drills": %s,\n' "$recorded"
        printf '  "stale_drills": %s,\n' "$stale"
        printf '  "missing_drills": %s,\n' "$missing"
        printf '  "local_drills": [\n'
        count=${#drill_scripts[@]}
        for i in "${!drill_scripts[@]}"; do
            state=${drill_states[$i]}
            heading=${drill_headings[$i]}
            if [ -n "$heading" ]; then
                heading_json=$(json_escape "${heading#\#\#\# }")
            else
                heading_json=null
            fi
            sep=","
            [ "$i" -lt $((count - 1)) ] || sep=""
            printf '    {"script": %s, "state": %s, "heading": %s, "reason": %s}%s\n' \
                "$(json_escape "${drill_scripts[$i]}")" "$(json_escape "$state")" \
                "$heading_json" "$(json_string_or_null "${drill_reasons[$i]}")" "$sep"
        done
        printf '  ]\n'
    fi
    printf '}\n'
else
    printf 'Owner checks (docs/operations.md#owner-handover):\n'
    for i in "${!check_numbers[@]}"; do
        title=${check_titles[$i]}
        closed=${check_closed[$i]}
        if [ -n "$closed" ]; then
            printf '  closed %s  (%s)\n' "$title" "${closed#\#\#\# }"
        elif [ "$CLOSED_ONLY" = 1 ]; then
            printf '  open   %s\n' "$title"
        elif [ "${check_values[$i]}" = SET ]; then
            printf '  open   %s  (values set)\n' "$title"
        else
            printf '  open   %s  (values missing)\n' "$title"
        fi
    done

    if [ "$CLOSED_ONLY" = 0 ]; then
        printf '\nLocal drills (latest recorded pass in %s):\n' "$PROGRESS"
        for i in "${!drill_scripts[@]}"; do
            state=${drill_states[$i]}
            heading=${drill_headings[$i]}
            label=${heading#\#\#\# }
            case "$state" in
                passed) printf '  passed     %s  (%s)\n' "${drill_scripts[$i]}" "$label" ;;
                stale) printf '  stale      %s  (%s; %s)\n' "${drill_scripts[$i]}" "$label" "${drill_reasons[$i]}" ;;
                *) printf '  no record  %s\n' "${drill_scripts[$i]}" ;;
            esac
        done

        printf '\n%d owner check(s) open (%d with values set); %d of %d local drills have a recorded pass.\n' \
            "$open_checks" "$set_values" "$recorded" "${#HANDOVER_DRILLS[@]}"
        if [ "$stale" -gt 0 ]; then
            printf 'warning: %d local drill pass(es) are stale (older than %s day(s), undated or in the future); rerun the drill and record the new pass.\n' \
                "$stale" "$MAX_AGE_DAYS"
        fi
    fi
fi

if [ "$CLOSED_ONLY" = 1 ]; then
    if [ "$STRICT" = 1 ] && [ "$open_checks" -gt 0 ]; then
        printf 'handover-status: not ready: %d owner check(s) open.\n' "$open_checks" >&2
        exit 1
    fi
    exit 0
fi

if [ "$STRICT" = 1 ] && [ "$ready" = false ]; then
    printf 'handover-status: not ready: %d owner check(s) open, %d local drill(s) with no record, %d stale pass(es).\n' \
        "$open_checks" "$missing" "$stale" >&2
    exit 1
fi
