#!/usr/bin/env bash
#
# Show the owner handover state in one view: for each of the six owner checks, whether it is
# closed in progress.md or still open and whether its values are set or missing, plus the latest
# recorded pass for each local drill. It is read-only and never prints a secret value.
#
# A check counts as closed when progress.md has a "###" heading whose body says "Owner check <n>
# closed". Values come from scripts/owner-checklist.sh for the same env file.
#
# Usage:
#   scripts/handover-status.sh
#   scripts/handover-status.sh --env-file deploy/prod.env.example --progress progress.md
#
# Options:
#   --env-file <file>   env file for the value state, default prod.env
#   --progress <file>   progress log to read, default progress.md
#
# Exit: 0 when the summary is printed, 2 for a missing progress file or a bad option.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROGRESS=progress.md
ENV_FILE=prod.env
while [ "$#" -gt 0 ]; do
    case "$1" in
        --progress) [ "$#" -ge 2 ] || { echo "handover-status: --progress needs a file" >&2; exit 2; }; PROGRESS=$2; shift 2 ;;
        --env-file) [ "$#" -ge 2 ] || { echo "handover-status: --env-file needs a file" >&2; exit 2; }; ENV_FILE=$2; shift 2 ;;
        -h|--help) sed -n '2,/^$/p' "$0"; exit 0 ;;
        *) echo "handover-status: unknown option $1" >&2; exit 2 ;;
    esac
done

[ -f "$PROGRESS" ] || { echo "handover-status: $PROGRESS does not exist" >&2; exit 2; }

value_states=$(bash scripts/owner-checklist.sh --state --env-file "$ENV_FILE")

# Print the latest "### " heading whose body holds the needle (when given) and matches pattern.
# A heading of level 1 to 3 ends the current body; only "###" headings are candidates.
latest_heading() {
    local needle=$1 pattern=$2
    awk -v needle="$needle" -v pattern="$pattern" '
        function check() {
            if (head != "" && (needle == "" || index(body, needle) > 0) &&
                tolower(body) ~ pattern) {
                last = head
            }
        }
        /^#{1,3} / { check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; next }
        { body = body " " $0 }
        END { check(); print last }
    ' "$PROGRESS"
}

printf 'Owner checks (docs/operations.md#owner-handover):\n'
open_checks=0
set_values=0
while IFS= read -r title; do
    title=${title%$'\r'}
    [ -n "$title" ] || continue
    number=${title%%.*}
    closed=$(latest_heading "" "owner check ${number} closed")
    value_state=$(printf '%s\n' "$value_states" | awk -v n="$number" '$1 == n { print $2 }')
    if [ -n "$closed" ]; then
        printf '  closed %s  (%s)\n' "$title" "${closed#\#\#\# }"
    elif [ "$value_state" = SET ]; then
        printf '  open   %s  (values set)\n' "$title"
        set_values=$((set_values + 1))
        open_checks=$((open_checks + 1))
    else
        printf '  open   %s  (values missing)\n' "$title"
        open_checks=$((open_checks + 1))
    fi
done < <(awk '
    /^## Owner handover/ { inside=1; next }
    inside && /^## / { exit }
    inside && /^### [1-6]\. / { sub(/^### /, ""); print }
' docs/operations.md)

drills=(
    scripts/verify-proxy.sh
    scripts/local-owner-drill.sh
    scripts/rehearse-key-rotation.sh
    scripts/rehearse-local-registry.sh
    scripts/rehearse-dataverse.sh
    scripts/rehearse-stripe-api.sh
    scripts/release-rehearsal.sh
    scripts/restore-drill.sh
    scripts/corpus-sign.sh
)

printf '\nLocal drills (latest recorded pass in %s):\n' "$PROGRESS"
passed=0
for drill in "${drills[@]}"; do
    heading=$(latest_heading "$drill" "(^|[^a-z])passed([^a-z]|$)")
    if [ -n "$heading" ]; then
        printf '  passed     %s  (%s)\n' "$drill" "${heading#\#\#\# }"
        passed=$((passed + 1))
    else
        printf '  no record  %s\n' "$drill"
    fi
done

printf '\n%d owner check(s) open (%d with values set); %d of %d local drills have a recorded pass.\n' \
    "$open_checks" "$set_values" "$passed" "${#drills[@]}"
