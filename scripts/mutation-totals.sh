#!/usr/bin/env bash
#
# Sum the pass the committed trial logs record, and check the files that quote it.
#
# Why it exists: MutationGateTests reads each list's own total from the log beside it, adds them, and
# requires the formatted pass ("6,111 s") in scripts/mutation-trials.sh, README.md and plan.md. A re-run
# of one list moves that sum in three files at once, and pull request #12 failed because those three
# still stated the previous one. This prints each list's total and ceiling, the pass, and the name of
# any file that does not state the pass, so the next run edits them once.
#
# The ceiling factors are read from scripts/mutation-trials.sh, not copied here: that file is where
# the driver applies them.
#
# Usage:
#   scripts/mutation-totals.sh
#
# Exit status:
#   0  every list has a log with a measured total, and all three files state the pass
#   1  a list has no log or no measured total in it, or a file does not state the pass
#
# Needs only bash and sed, so it runs on a workstation and in the SDK image.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

DRIVER=scripts/mutation-trials.sh
FAILED=0

fail() {
    printf 'FAIL  %s\n' "$1" >&2
    FAILED=1
}

format() {
    local n=$1 out=''
    while [ "${#n}" -gt 3 ]; do
        out=",${n: -3}$out"
        n=${n:0:${#n}-3}
    done
    printf '%s%s' "$n" "$out"
}

factor=$(sed -n 's/.*measured \* \([0-9][0-9]*\) + \([0-9][0-9]*\).*/\1/p' "$DRIVER" | head -n 1)
floor=$(sed -n 's/.*measured \* \([0-9][0-9]*\) + \([0-9][0-9]*\).*/\2/p' "$DRIVER" | head -n 1)

if [ -z "$factor" ] || [ -z "$floor" ]; then
    printf 'FAIL  %s no longer states a measured ceiling as measured * <factor> + <seconds>\n' "$DRIVER" >&2
    exit 1
fi

printf '%-34s %9s %10s\n' list seconds ceiling

pass=0
ceilings=0

for list in mutation/trials/*.txt; do
    if [ ! -e "$list" ]; then
        printf 'FAIL  no lists in mutation/trials\n' >&2
        exit 1
    fi

    name=$(basename "${list%.txt}")
    log="${list%.txt}.log"

    if [ ! -f "$log" ]; then
        fail "$name has no committed log ($log)"
        continue
    fi

    seconds=$(sed -n 's/.*without a verdict in \([0-9][0-9]*\)s.*/\1/p' "$log" | tail -n 1)

    if [ -z "$seconds" ]; then
        fail "$name's log carries no measured total: every run writes its summary line into the log"
        continue
    fi

    ceiling=$((seconds * factor + floor))
    pass=$((pass + seconds))
    ceilings=$((ceilings + ceiling))
    printf '%-34s %9s %10s\n' "$name" "$(format "$seconds")" "$(format "$ceiling")"
done

formatted=$(format "$pass")

printf '\npass total: %s s (%s minutes)\n' "$formatted" "$(((pass + 30) / 60))"
printf 'measured ceilings: %s s (%s minutes)\n' "$(format "$ceilings")" "$(((ceilings + 30) / 60))"

for file in "$DRIVER" README.md plan.md; do
    if grep -qF "$formatted s" "$file"; then
        printf 'states %s s: %s\n' "$formatted" "$file"
    else
        fail "$file does not state \"$formatted s\": update the pass total there, or re-run the list whose log changed"
    fi
done

if [ "$FAILED" -ne 0 ]; then
    printf '\nFAIL  the logs and the files that quote them disagree\n' >&2
    exit 1
fi

printf '\nthe logs and the three files state the same pass\n'
