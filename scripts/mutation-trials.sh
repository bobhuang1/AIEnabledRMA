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
# .github/workflows/mutation-trials-scheduled.yml runs this weekly (Friday 03:47 UTC).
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
# Each list is stopped at its own ceiling: three times what it cost in the log committed beside it, plus ten
# minutes - a slower runner stretches each list's own history with it, rather than tripping a hand-set
# seconds-per-row. A list that has never run has no log, so its ceiling is the default: 240 seconds a row plus
# five minutes, about twice the slowest row measured here (224 s, 2026-12-07). A bound on a row is not a
# bound on the list: 159 rows at the ten minutes a hanging row may take is a day, and the job would be killed
# with the lists after the bad one never run. The ceiling is also capped by what the job has left - 290
# minutes, ten inside the workflow's 300 for checkout and the upload - after reserving every later list's
# measured time, five minutes for its build and control and its own deferral, so a list whose rows each hang
# cannot take the night the later ones need. The caps bound a list, not the night: ten lists at the row-count
# default are 686 minutes against the job's 300, and the measured ceilings sum to about 406, so a night
# several times slower than the committed logs cannot run every list to completion inside the job. The share
# above is what ends such a night - stopping the list whose time no longer fits while still attempting the
# ones after it; only a list with no time left to start is skipped - and only an overridden or removed share
# leaves the job timeout to kill the run with the later lists unrun. The logs committed beside the ten
# lists add up to 6,111 s - 102 minutes end to end, what the job's 300 minutes covers: the 2026-12-07
# pass took 5,322 s, and the scope-guard list was re-run on 2026-12-14 in 1,157 s on a slower machine -
# and each list's own figure is in its log, which is what the ceilings are checked against. A
# stopped list fails like a survivor does, and the lists after it are still attempted.
# MUTATION_TRIALS_LIST_TIMEOUT overrides both ceilings, which is how a bound is proved with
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

# The job's allowance, ten minutes inside the workflow's 300-minute timeout for checkout and the log
# upload. A list's ceiling is its own allowance or what the job has left after reserving every later
# list's measured time, a build-and-control margin and a deferral for it, whichever is smaller: the
# allowance bounds one list, and this bounds the night, so a list whose rows each hang cannot take the
# time the later ones need. MUTATION_TRIALS_LIST_TIMEOUT overrides both, which is how a bound is proved
# with seconds.
JOB_TIMEOUT=${MUTATION_TRIALS_JOB_TIMEOUT:-$((290 * 60))}
RUN_START=$SECONDS

# A list ceiling fires between container runs, not inside one: the trial traps the signal but cannot exit
# until the row in flight returns from its own ten-minute bound, so a stopped list overruns by up to one
# row plus the settle. That term is part of every ceiling here - the ceiling plus the deferral, not the
# ceiling alone, is what the job has to cover.
DEFERRAL=${MUTATION_TRIALS_DEFERRAL:-660}

# What a list cost the last time it ran, from the summary every run writes into its log; a list with no
# log is reserved the five minutes its build and control cost and nothing more.
measured_seconds() {
    local log="${1%.txt}.log" seconds
    seconds=$(sed -n 's/.*without a verdict in \([0-9][0-9]*\)s.*/\1/p' "$log" 2>/dev/null | tail -n 1)
    printf '%s' "${seconds:-0}"
}

failed=0
lists=0
rows=0

for ((i = 0; i < ${#LISTS[@]}; i++)); do
    list=${LISTS[$i]}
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

    printf '\n-- %s (%s row(s))\n' "$list" "$count"

    if [ "$MODE" = check ]; then
        lists=$((lists + 1))
        rows=$((rows + count))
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

    # The list's own ceiling: three times what it cost in its committed log plus ten minutes, or the row-count
    # default for one that has never run. It is then bounded by what the job has left once every later list is
    # reserved its measured time, five minutes for its build and control and its own deferral, so one list
    # cannot spend the time the later ones need. A list with no time left is not started rather than run
    # against a ceiling of zero.
    measured=$(measured_seconds "$list")
    if [ "$measured" -gt 0 ]; then
        allowance=$((measured * 3 + 600))
    else
        allowance=$((count * 240 + 300))
    fi

    reserve=0
    for ((j = i + 1; j < ${#LISTS[@]}; j++)); do
        reserve=$((reserve + $(measured_seconds "${LISTS[$j]}") + 300 + DEFERRAL))
    done

    remaining=$((JOB_TIMEOUT - (SECONDS - RUN_START) - DEFERRAL - reserve))

    if [ -z "${MUTATION_TRIALS_LIST_TIMEOUT:-}" ] && [ "$remaining" -le 0 ]; then
        printf 'FAIL  %s has no time left in the job and was not started; the lists after it still run\n' "$list" >&2
        failed=$((failed + 1))
        continue
    fi

    # Counted only once the list starts, so a list the job had no time for is named in the failure and
    # not also reported as one the run worked through.
    lists=$((lists + 1))
    rows=$((rows + count))

    budget=${MUTATION_TRIALS_LIST_TIMEOUT:-$allowance}

    if [ -z "${MUTATION_TRIALS_LIST_TIMEOUT:-}" ] && [ "$remaining" -lt "$budget" ]; then
        budget=$remaining
    fi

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
