#!/usr/bin/env bash
#
# Every committed mutant trial, in one pass. `scripts/mutation-trial.sh` checks one list; this runs
# all of them, each against the file, project and control the list names in its own header, and fails
# when any row survives.
#
# Why it exists: the lists in mutation/trials/ are the red-first evidence behind every "pinned" claim
# in the mutation journal, and nothing ran them once they were written. Evidence nothing re-checks is
# evidence that rots quietly - a moved line, a renamed test, an assertion weakened until the row no
# longer fails - and the mutants the shard runner cannot see at all were never checked by anything:
# the function-word list's literals are static-initializer mutants, initialised once by the runner's
# in-process execution, so the shard reports all 59 as surviving however good the tests are. Those two
# rows are killed here or they are not killed anywhere.
# .github/workflows/mutation-trials-scheduled.yml runs this nightly.
#
# Usage:
#   scripts/mutation-trials.sh          # every list, one mutant at a time, through docker
#   scripts/mutation-trials.sh --check   # resolve every row against its file; no docker, no rebuild
#
# Each list names its own parameters, which is why there is no table of them here or in the workflow:
#   # trial: file <the file being mutated>
#   # trial: project <the project that file builds in>
#   # trial: control <the test class run once on the unmutated file>
# A list that leaves one out is refused rather than run against the policy evaluator's defaults: a new
# list that forgot its header would otherwise spend an hour mutating a file it does not mention, and
# the only sign of it would be rows that do not resolve.
#
# Each list is stopped at its own ceiling: ninety seconds for every row it has, plus five minutes for the
# build and the control. Ninety is three and a half times a typical row measured here (23-26 s) and one and a
# half times the slowest row seen, the first of a list (60 s, 2026-12-07) - it also builds more of the tree
# than the rows after it - and it is the largest round allowance whose ten caps still fit the job's 300
# minutes, where 120 s a row would need 368. A bound on a row is not a bound on the list: 159 rows at the ten
# minutes a hanging row may take is a day, and the job would be killed with the lists after the bad one never
# run. The ten ceilings add up to 159 x 90 s + 10 x 300 s = 17,310 s -
# 288 minutes - against the job's own 300, so a night in which every list reaches its cap still ends with a
# report rather than a runner kill. A stopped list fails like a survivor does, and the lists after it are
# still attempted. MUTATION_TRIALS_LIST_TIMEOUT overrides the ceiling, which is how the bound is proved with
# seconds rather than an hour.
#
# MUTATION_TRIALS_LOGS=<directory> keeps one log per list there, and the job uploads it. The logs
# committed beside the lists are the evidence of the pass that produced their verdicts, so this script
# does not write to them.
#
# Exit status:
#   0  every list resolved (--check), or every row of every list was killed and every control passed
#   1  a list names no file, project or control, a row no longer resolves, a mutant survived, a build
#      failed, or a control run failed. Every list is still attempted: one broken list must not hide
#      the verdict of the ones after it, which is the same reason the shard matrix does not fail fast.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

MODE=run

while [ $# -gt 0 ]; do
    case "$1" in
        --check) MODE=check; shift ;;
        -h|--help) sed -n '2,40p' "$0"; exit 0 ;;
        *)
            printf 'FAIL  trials\n        unknown option %s\n' "$1" >&2
            exit 1
            ;;
    esac
done

LISTS=(mutation/trials/*.txt)

if [ ! -e "${LISTS[0]}" ]; then
    printf 'FAIL  trials\n        no lists in mutation/trials\n' >&2
    exit 1
fi

LOGS=${MUTATION_TRIALS_LOGS:-}

if [ -n "$LOGS" ]; then
    mkdir -p "$LOGS"
fi

# Refused rather than run unbounded, for the reason the trial gives for its own bound: a list stopped at a
# ceiling is a failed list the next run can try again, and a job stopped at its own ceiling is a night with
# no report at all.
if [ "$MODE" != check ]; then
    command -v timeout >/dev/null 2>&1 || {
        printf 'FAIL  trials\n        timeout is required to stop a list that hangs\n' >&2
        exit 1
    }
fi

failed=0
lists=0
rows=0

for list in "${LISTS[@]}"; do
    # Resolved before the run rather than left to the runner's defaults: a list that names no control
    # would pass every row and then run the policy evaluator's test class, which is a green tick about
    # the wrong file.
    for field in file project control; do
        if ! grep -qE "^# trial: $field [^ ]" "$list"; then
            printf 'FAIL  %s names no %s: add "# trial: %s <...>" to its header\n' "$list" "$field" "$field" >&2
            failed=$((failed + 1))
            continue 2
        fi
    done

    count=$(grep -cvE '^(#|$)' "$list" || true)
    lists=$((lists + 1))
    rows=$((rows + count))

    printf '\n-- %s (%s row(s))\n' "$list" "$count"

    if [ "$MODE" = check ]; then
        if bash ./scripts/mutation-trial.sh --check "$list"; then
            printf 'PASS  %s resolved against the file it names\n' "$list"
        else
            printf 'FAIL  %s has a row that no longer matches its file\n' "$list" >&2
            failed=$((failed + 1))
        fi
        continue
    fi

    arguments=("$list")

    if [ -n "$LOGS" ]; then
        arguments+=(--log "$LOGS/$(basename "${list%.txt}").log")
    fi

    # The list's own ceiling, from its row count: ninety seconds a row, plus the build and the control. The
    # header works that number out from the rows every run now reports. Bounding the rows one at a time is not
    # bounding their sum, and the sum is what takes the job.
    budget=${MUTATION_TRIALS_LIST_TIMEOUT:-$((count * 90 + 300))}

    # 124 is the list stopping, not the list failing a row: the trial that is killed settles its own tree on
    # the way out, so the next list starts from a tree this one put back.
    list_status=0
    timeout "$budget" bash ./scripts/mutation-trial.sh "${arguments[@]}" || list_status=$?

    if [ "$list_status" = 0 ]; then
        printf 'PASS  %s (%s row(s) killed, control green)\n' "$list" "$count"
    else
        if [ "$list_status" = 124 ]; then
            printf 'FAIL  %s did not finish within %ss and was stopped; the lists after it still run\n' \
                "$list" "$budget" >&2
        else
            printf 'FAIL  %s (%s row(s)) did not pass; every row has to kill its mutant and the control has to stay green\n' \
                "$list" "$count" >&2
        fi

        failed=$((failed + 1))
    fi
done

if [ "$MODE" = check ]; then
    printf '\n== %s list(s), %s row(s) resolved against the files they name\n' "$lists" "$rows"
else
    printf '\n== %s list(s), %s row(s) run one mutant at a time\n' "$lists" "$rows"
fi

if [ "$failed" -ne 0 ]; then
    printf 'FAIL  %s list(s) did not pass\n' "$failed" >&2
    exit 1
fi

if [ "$MODE" = check ]; then
    printf 'every row still resolves; run without --check to prove them red\n'
else
    printf 'every row killed its mutant, and every unmutated file is green under its control\n'
fi
