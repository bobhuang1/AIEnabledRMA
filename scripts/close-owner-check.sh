#!/usr/bin/env bash
#
# Append a valid "(owner check <n> closed)" entry to progress.md after the closing proof passes,
# then check that scripts/handover-status.sh lists check n as closed. It never prints a secret
# value and refuses an empty, placeholder or secret-looking proof.
#
# Usage:
#   scripts/close-owner-check.sh 5 --proof "the dry-run report listed 12 prepared cases"
#   scripts/close-owner-check.sh 2 --proof "the webhook answered 200" --progress progress.md
#   scripts/close-owner-check.sh 4 --proof - < proof.txt
#   scripts/close-owner-check.sh 5 --proof "..." --dry-run   # print the entry, change nothing
#
# Options:
#   <n>                   check number from the Owner handover list
#   --proof <text|->      what the closing proof printed; required. Use - to read it from stdin.
#   --progress <file>     progress log to append, default progress.md
#   --dry-run             print the entry, the check result and any order warning, leave
#                         progress.md unchanged
#
# The proof text is folded onto one line and must not look like a key, token or other long value:
# write what the proof printed, not the credential. The new entry is checked with
# scripts/handover-status.sh --closed-only on a temporary copy before progress.md is changed, so a
# failed check leaves progress.md unchanged and a retry is not refused as "already closed". After
# the append it lists the owner checks still open, in order, and warns when check 2 closes while
# check 1 is still open.
#
# Exit: 0 when the temporary check lists the entry as closed (with --dry-run: when the entry is
# valid and would be listed) and the entry is appended;
# 1 when the temporary check does not list the entry as closed (progress.md is unchanged); 2 for
# bad usage, a missing progress file, a proof that looks like a secret or names another closed
# owner check, or a check that is already recorded as closed.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"

CHECK=""
PROOF=""
PROGRESS=progress.md
DRY_RUN=0
DATE=$(date -u +%F)

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --proof) [ "$#" -ge 2 ] || usage 2; PROOF=$2; shift 2 ;;
        --progress) [ "$#" -ge 2 ] || usage 2; PROGRESS=$2; shift 2 ;;
        --dry-run) DRY_RUN=1; shift ;;
        -h|--help) usage 0 ;;
        -*) echo "close-owner-check: unknown option $1" >&2; usage 2 ;;
        *)
            if [ -z "$CHECK" ]; then
                CHECK=$1
                shift
            else
                echo "close-owner-check: unexpected argument $1" >&2
                usage 2
            fi
            ;;
    esac
done

total_checks=$(handover_owner_check_count)
case "$CHECK" in
    ''|0|*[!0-9]*)
        echo "close-owner-check: the check number must be from 1 to $total_checks" >&2
        usage 2
        ;;
esac
if [ "$CHECK" -gt "$total_checks" ]; then
    echo "close-owner-check: the check number must be from 1 to $total_checks" >&2
    usage 2
fi

if [ "$PROOF" = "-" ]; then
    PROOF=$(cat)
fi

# Keep the entry on one line: fold line breaks and runs of white space to one space.
PROOF=$(printf '%s' "$PROOF" | tr '\r\n' '  ' | sed -e 's/[[:space:]]\{1,\}/ /g' -e 's/^ //' -e 's/ $//')

case "$PROOF" in
    ""|*"<"*|*">"*)
        echo "close-owner-check: --proof needs what the closing proof printed, not a placeholder" >&2
        exit 2
        ;;
esac

if printf '%s' "$PROOF" | grep -Eiq '(^|[^a-z0-9])owner check [0-9]+ closed'; then
    echo "close-owner-check: --proof must not name an owner check as closed" >&2
    exit 2
fi

proof_looks_like_secret() {
    if printf '%s' "$1" | grep -Eiq \
        '(^|[^a-z0-9])(sk|pk|rk)_[a-z0-9]|whsec_[a-z0-9]|bearer[[:space:]]|(token|secret|password|key)=|[a-f0-9]{32,}|aiza[0-9a-z_-]{35}|(akia|asia)[0-9a-z]{16}|gh[pousr]_[a-z0-9]{20,}|github_pat_[a-z0-9_]{20,}|xox[a-z]-[a-z0-9-]{10,}|eyj[0-9a-z_-]{8,}\.'; then
        return 0
    fi
    # A long base64 or base64url value with an uppercase letter or digit is a key or token.
    printf '%s' "$1" | awk '
        function check(token) {
            if (length(token) >= 40 && token ~ /^[A-Za-z0-9+\/=]+$/ && token ~ /[A-Z0-9]/) found = 1
        }
        {
            n = split($0, tokens, /[^A-Za-z0-9+\/=]+/)
            for (i = 1; i <= n; i++) check(tokens[i])
        }
        END { exit found ? 0 : 1 }
    '
}

if proof_looks_like_secret "$PROOF"; then
    echo "close-owner-check: --proof looks like it holds a secret; write what the proof printed, not the key, token or credential" >&2
    exit 2
fi

[ -f "$PROGRESS" ] || { echo "close-owner-check: $PROGRESS does not exist" >&2; exit 2; }

is_listed_closed() {
    local file=$1 status
    status=$(bash scripts/handover-status.sh --closed-only --progress "$file") || return 1
    printf '%s\n' "$status" | grep -E "^  closed ${CHECK}\." >/dev/null
}

open_check_numbers() {
    local file=$1
    bash scripts/handover-status.sh --closed-only --progress "$file" \
        | awk '/^  open   [0-9]+\./ { number = $2; sub(/\./, "", number); printf "%s%s", sep, number; sep = ", " }'
}

if is_listed_closed "$PROGRESS"; then
    echo "close-owner-check: owner check ${CHECK} is already recorded as closed in $PROGRESS" >&2
    exit 2
fi

case "$PROOF" in
    *.) entry="- Owner check ${CHECK} closed: ${PROOF}" ;;
    *) entry="- Owner check ${CHECK} closed: ${PROOF}." ;;
esac

append_entry() {
    local file=$1
    if [ -s "$file" ] && [ -n "$(tail -c 1 "$file")" ]; then
        printf '\n' >>"$file"
    fi
    printf '\n### %s (owner check %s closed)\n\n%s\n' "$DATE" "$CHECK" "$entry" >>"$file"
}

candidate=$(mktemp "${TMPDIR:-/tmp}/close-owner-check.XXXXXX")
trap 'rm -f "$candidate"' EXIT
cp "$PROGRESS" "$candidate"
append_entry "$candidate"
if ! is_listed_closed "$candidate"; then
    echo "close-owner-check: scripts/handover-status.sh does not list owner check ${CHECK} as closed; $PROGRESS is unchanged" >&2
    exit 1
fi

open_list=$(open_check_numbers "$candidate")
warning=""
if [ "$CHECK" = 2 ]; then
    case ",$open_list," in
        *,1,*) warning='warning: check 2 uses the hostname and TLS from check 1, which is still open.' ;;
    esac
fi

if [ "$DRY_RUN" = 1 ]; then
    printf 'Dry run: would add to %s:\n\n### %s (owner check %s closed)\n\n%s\n\nscripts/handover-status.sh lists owner check %s as closed. %s is unchanged.\n' \
        "$PROGRESS" "$DATE" "$CHECK" "$entry" "$CHECK" "$PROGRESS"
    [ -z "$warning" ] || printf '%s\n' "$warning"
    exit 0
fi

append_entry "$PROGRESS"

printf 'Added to %s:\n\n### %s (owner check %s closed)\n\n%s\n\nscripts/handover-status.sh lists owner check %s as closed.\n' \
    "$PROGRESS" "$DATE" "$CHECK" "$entry" "$CHECK"

if [ -z "$open_list" ]; then
    printf 'All %d owner checks are closed.\n' "$total_checks"
else
    printf 'Owner checks still open: %s.\n' "$open_list"
    [ -z "$warning" ] || printf '%s\n' "$warning"
fi
