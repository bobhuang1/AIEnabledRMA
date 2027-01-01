#!/usr/bin/env bash
#
# Mutation testing over the code where a wrong branch is a wrong decision: the policy evaluator, the
# operator and payment operations, and the redactor. Run every Monday and Thursday by .github/workflows/mutation.yml.
#
# Every batch in this repository has been mutation-checked by hand — break the code, watch the test
# go red, put it back — and that is exactly the step that disappears when a change is rushed. This
# runs the same idea mechanically, counts what survived, and compares the number with a committed
# budget that must not rise.
#
# Usage:
#   scripts/mutation.sh                                     # every project, in the default order
#   MUTATION_PROJECTS=privacy scripts/mutation.sh           # one of them
#   MUTATION_MEASURE=1 MUTATION_PROJECTS=domain-policy scripts/mutation.sh   # measure, do not compare
#
# MUTATION_MEASURE=1 runs the projects and reports what they produced without comparing anything.
# That is how a first budget is taken: the gate refuses a project with no budget, and a refusal that
# also refuses the run which could produce one leaves nothing to do. The numbers still come from the
# JSON reports, so two such runs can be compared mutant for mutant before either becomes a budget.
#
# MUTATION_REPORTS=<directory> copies each project's JSON report there before the working tree is
# deleted. CI uploads that directory: a report is the only form in which a run can be checked later,
# and two runs are compared mutant for mutant from the files rather than from a summary line.
#
# The JSON answers both questions a report is kept for. What survived is counted here; which test
# killed what is `scripts/mutation-report.pl killers <tree> <project>`, which resolves the ids in a
# mutant's killedBy through the report's own testFiles table. Nothing else has to be copied, and a
# question about a test's kills can be answered from the artifact instead of by re-running the shard.
#
# A project with no entry in the budget is reported and skipped, not fatal. Refusing the whole list
# over one unmeasured project meant the budgets that do exist were never compared with a run: privacy
# was measured on 2026-12-02 and its 178 mutants went unchecked from then on, because the five domain
# shards had no entry. The projects that have budgets are gated and the rest are named with the
# command that measures them. An entry that exists but cannot be read is still refused: that is a
# broken number, not a missing one.
#
# MUTATION_SELECT=1 prints which projects a run would gate and which it would report, and exits.
#
# Exit status:
#   0  survivors at or below the budget in mutation/baseline.json — or, measuring, every project
#      finished and its report was counted (a measurement is not a pass, and says so). A run with
#      budgets for some projects gates those and reports the rest, so 0 means every project it
#      gated stayed within its budget
#   1  a survivor count rose, no project in the run had a budget to compare against, or the run
#      could not be counted at all
#
# Requirements: docker and perl. Stryker runs inside the pinned SDK image, the same way every other
# gate here runs, and needs a PostgreSQL for the live suites that cover the operations. Perl reads
# every JSON document the gate looks at - the run's reports and the budget - through
# scripts/mutation-report.pl: the counting rule has to be runnable by the suite, and the SDK image the
# suite runs in carries perl and no python.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector:pg16}
NETWORK=rma-mutation
DATABASE=rma-mutation-pg
BASELINE=mutation/baseline.json

# A budget is a measurement of one tool. Stryker 5.1 and 5.2 do not promise the same mutant set, so a
# run of the pinned tool compared against numbers another version produced reports a harness change as
# a code change, or the other way round. Both versions are printed before any mutant runs; the budgets
# and the pin move together in the commit that re-measures them ("stryker" in mutation/baseline.json).
PINNED_STRYKER=$(perl -0ne 'print $1 if /"dotnet-stryker"\s*:\s*\{[^}]*?"version"\s*:\s*"([^"]+)"/s' .config/dotnet-tools.json)
BUDGET_STRYKER=$(perl -0ne 'while (/"stryker"\s*:\s*"([^"]+)"/g) { $seen{$1} = 1 } END { print join(q{,}, sort keys %seen) }' "$BASELINE")
printf 'stryker: pinned %s, budgets measured with %s\n' "${PINNED_STRYKER:-unknown}" "${BUDGET_STRYKER:-unknown}"
WORK=$(mktemp -d)
TREE="$WORK/tree"
# One project per concern rather than one for the whole Domain assembly, and what a shard's filter costs
# is the order in it rather than its length: a mutant stops at the first test that fails, so a slow class
# early in the filter is paid by every mutant the classes after it would have killed. Measured 2026-12-05
# on the policy shard, the same 95 mutants each way: with WebWizardTests (35 host tests, 2 m 10 s) in the
# filter, 1 h 54 m 44 s, about 72 s a mutant; with the class out of it, 2 m 22 s on the runner, about
# 1.5 s a mutant.
#
# The 190.6 s figure this comment used to carry was a whole `--no-incremental` build of the test project
# with one file touched, not a per-mutant price, and the model that replaced it - "a mutant pays its
# shard's filter, so a split is worth the difference in filter passes" - was wrong in the same
# direction. Sharding is still worth about a quarter of the work, but a shard exists first so its report
# can be attributed, checked and budgeted on its own: the policy shard's wizard class left the filter on
# 2026-12-05 once the two mutants it alone killed were pinned in the fast suite, and a class is only
# ever where a mutant happens to die, which is a thing that can move.
PROJECTS=${MUTATION_PROJECTS:-"domain-policy domain-operations domain-payment domain-retention domain-webhooks namepass privacy domain-scope rag-retrieval"}

# A project with no budget cannot be gated, and the only way to give it one is to run it first.
MEASURE=${MUTATION_MEASURE:-0}
REPORTS=${MUTATION_REPORTS:-}

fail() { printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2; exit 1; }

cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: container %s, working directory %s\n' "$DATABASE" "$WORK"
        return
    fi

    docker rm -f "$DATABASE" >/dev/null 2>&1 || true
    docker network rm "$NETWORK" >/dev/null 2>&1 || true

    # The container writes its reports as root; deleting through the mount from a non-root user
    # fails, and under `set -e` an EXIT trap that fails reports a green run as a red one.
    if [ -d "$WORK" ]; then
        docker run --rm -v "$(winpath "$WORK"):/work" "$SDK_IMAGE" \
            bash -lc 'find /work -mindepth 1 -delete' >/dev/null 2>&1 || true
        rm -rf "$WORK" >/dev/null 2>&1 || true
    fi
}

trap cleanup EXIT

winpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

[ -f "$BASELINE" ] || fail "mutation" "$BASELINE is missing: the run has nothing to compare against"

command -v perl >/dev/null 2>&1 || fail "mutation" "perl is required: scripts/mutation-report.pl counts the reports and reads the budget with it"

# A budget is a measurement or it is nothing. This file used to hold 9999 for both numbers: a value no
# run can reach, so the comparison below could never fail and the nightly job reported a pass without
# ever having measured anything. Each project therefore records the mutant total its budget was taken
# from, and a budget larger than that total is refused here rather than noticed in a review.
#
# The budgets are per project rather than one pair for everything: the privacy project is measured and
# the five domain shards are not yet, and a single pair of numbers could not say which of them produced it.
# A project with no entry is refused before anything starts, because the alternative is comparing its
# survivors with another project's measurement and calling that a pass.
#
# The budget is read by the same perl file that counts the reports: one reader, so the two cannot
# disagree about what a field means.
budget_field() { perl scripts/mutation-report.pl field "$BASELINE" "$1"; }

# "yes mutants survivors noCoverage" for one project, "no" when it has no entry at all: the caller
# has to tell a measurement that never happened from an entry it cannot read, and only the second one
# is worth refusing the run over.
budget_for() { perl scripts/mutation-report.pl entry "$BASELINE" "$1"; }

for project in $PROJECTS; do
    [ -f "mutation/stryker-$project.json" ] || fail "mutation" "no config for '$project' (mutation/stryker-$project.json)"
done

# Which projects this run gates, and which it only reports. A budget is a measurement or it is
# nothing, so an entry that exists is validated before anything starts; an entry that does not exist
# is a measurement that has not happened yet, which is reported with the command that takes it. The
# two lists are what the run, the counting and the comparison are built from.
GATED=""
UNBUDGETED=""

if [ "$MEASURE" = 1 ]; then
    # A measurement is the run a budget is taken from, so every project asked for is run and nothing
    # is compared: requiring a budget first would refuse the only run that can produce one.
    GATED=$PROJECTS
else
    for project in $PROJECTS; do
        read -r budget_present budget_mutants budget_survived budget_uncovored <<<"$(budget_for "$project")"

        if [ "$budget_present" != yes ]; then
            UNBUDGETED="$UNBUDGETED $project"
            continue
        fi

        case "$budget_mutants" in
            ''|*[!0-9]*) fail "mutation" "$BASELINE has no measured mutant total for '$project' (projects.$project.mutants): an entry without a total cannot say what it was measured over" ;;
        esac
        [ "$budget_mutants" -gt 0 ] || fail "mutation" "$BASELINE records 0 mutants for '$project', so nothing was measured"

        case "$budget_survived" in
            ''|*[!0-9]*) fail "mutation" "$BASELINE projects.$project.survivors is not a whole number" ;;
        esac
        case "$budget_uncovored" in
            ''|*[!0-9]*) fail "mutation" "$BASELINE projects.$project.noCoverage is not a whole number" ;;
        esac

        if [ "$budget_survived" -gt "$budget_mutants" ] || [ "$budget_uncovored" -gt "$budget_mutants" ]; then
            fail "mutation" "a budget for '$project' in $BASELINE is larger than the $budget_mutants mutants its run recorded, so it cannot fail. That is the placeholder this file used to hold (9999), not a measurement."
        fi

        GATED="$GATED $project"
    done

    GATED=${GATED# }
    UNBUDGETED=${UNBUDGETED# }

    # A date beside a budget is what makes it somebody's measurement, and only a run that gates
    # something needs one.
    if [ -n "$GATED" ]; then
        budget_measured=$(budget_field measured)

        [ -n "$budget_measured" ] || fail "mutation" "$BASELINE records no measurement date, so its budgets are nobody's measurement"
    fi
fi

if [ "${MUTATION_SELECT:-0}" = 1 ]; then
    printf 'gated: %s\n' "${GATED:-none}"
    printf 'not gated (no budget): %s\n' "${UNBUDGETED:-none}"
    exit 0
fi

command -v docker >/dev/null 2>&1 || fail "mutation" "docker is required"

if [ -z "$GATED" ]; then
    printf 'FAIL  mutation\n        no project in this run has a budget (%s), so nothing was gated. Measure one with\n        MUTATION_MEASURE=1 MUTATION_PROJECTS=<project> bash ./scripts/mutation.sh\n' "$PROJECTS" >&2
    exit 1
fi

if [ "$MEASURE" = 0 ]; then
    printf '\n== mutation: %s, budget in %s\n' "$GATED" "$BASELINE"
    [ -z "$UNBUDGETED" ] || printf '   not gated, no budget: %s\n' "$UNBUDGETED"
else
    printf '\n== mutation: %s, measured and not compared (MUTATION_MEASURE=1)\n' "$PROJECTS"
fi

# The operations suites talk to PostgreSQL, and a mutant they would have killed cannot be called
# killed by a suite that skipped them.
docker network create "$NETWORK" >/dev/null 2>&1 || true
docker rm -f "$DATABASE" >/dev/null 2>&1 || true
docker run -d --name "$DATABASE" --network "$NETWORK" \
    -e POSTGRES_USER=rmauser \
    -e POSTGRES_PASSWORD=rmapassword \
    -e POSTGRES_DB=rmadev \
    "$PG_IMAGE" >/dev/null

ready=no
for _ in $(seq 1 60); do
    if docker exec "$DATABASE" pg_isready -U rmauser -d rmadev >/dev/null 2>&1; then
        ready=yes
        break
    fi
    sleep 1
done
[ "$ready" = yes ] || fail "mutation" "PostgreSQL never accepted connections, so the live suites would skip"

mkdir -p "$TREE"
tar -cf - --exclude=./.git --exclude=./data --exclude=./mutation-reports \
    --exclude=./mutation-reports-out --exclude='*/bin' --exclude='*/obj' . | tar -xf - -C "$TREE"

for project in $GATED; do
    config="mutation/stryker-$project.json"
    filter=$(perl -0ne 'print $1 if /"test-case-filter"\s*:\s*"([^"]+)"/' "$config")

    [ -n "$filter" ] || fail "$project" "$config names no test-case-filter, so the shard cannot prove its tests pass before a mutant runs"

    printf '\n-- %s: %s\n' "$project" "$config"

    # The shard's own filter has to pass on the unmutated tree first. A failing baseline test is
    # counted by Stryker as killing every mutant it runs under, so on 2026-12-13 a slow machine's
    # wall-clock failure in RetrievalCostTests made 149 mutants look killed on the rag-retrieval
    # shard when the faster runner found 42 survivors. A red or skipping baseline stops the shard
    # before the first mutant exists.
    if ! MSYS_NO_PATHCONV=1 docker run --rm --network "$NETWORK" \
        -v "$(winpath "$TREE"):/src" \
        -v rma-verify-all-nuget:/root/.nuget/packages \
        -w /src/tests/AIEnabledRma.Tests \
        -e "RMA_TEST_CONNECTION=Host=$DATABASE;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword" \
        "$SDK_IMAGE" bash -lc "
            set -euo pipefail
            dotnet tool restore >/dev/null
            echo 'baseline: running the shard filter on unmutated code before any mutant'
            dotnet test /src/tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --filter \"$filter\" --nologo --verbosity quiet 2>&1 | tee /tmp/baseline-$project.log
            if grep -Eq 'Skipped:[[:space:]]+[1-9]|No test matches|No test is available' /tmp/baseline-$project.log; then
                echo 'baseline failed: the shard filter skipped tests or matched none' >&2
                exit 1
            fi
            dotnet stryker -f /src/$config --output /src/mutation-reports/$project --verbosity warning
        "; then
        fail "$project" "the baseline test run or stryker did not finish"
    fi

    # Copied now, while the tree exists: cleanup deletes it from an EXIT trap, and a report deleted with
    # it is a measurement nobody can check later. Read only, because the container wrote these files as
    # root and copying them out is all a non-root user can do with them.
    if [ -n "$REPORTS" ]; then
        mkdir -p "$REPORTS/$project"

        if [ -d "$TREE/mutation-reports/$project" ]; then
            find "$TREE/mutation-reports/$project" -type f -name '*.json' \
                -exec cp -f {} "$REPORTS/$project/" \;
        fi

        if [ -z "$(ls -A "$REPORTS/$project" 2>/dev/null)" ]; then
            printf 'no JSON report to copy for %s\n' "$project" >&2
        fi
    fi
done

# Count from the JSON reports rather than from the console summary: the number this gate compares
# has to be the number the report holds, and a log line is one formatting change away from lying.
# One row per project, because each project is compared with its own budget.
#
# Only the mutants the run put through the tests are mutants here. A report carries a row for every
# mutant Stryker created, including the ones outside the mutate filter and the ones that did not
# compile: the webhooks shard's first report holds 1066 rows for the 18 mutants it tested, 1006 of
# them Ignored and 42 CompileError. Counting rows made the total a number no budget could describe -
# 59 times that shard's real size - and each survivor a fraction of it. Those rows are counted apart
# and printed below the run; they are not part of the population a budget is measured over.
#
# A mutant that timed out is detected. The run was killed because the mutant changed what the code
# does, which is the evidence a failing assertion is; counting it as neither a kill nor a survivor
# reported a shard whose mutants hang as one with no mutants and no holes at all. Runtime errors are
# read the same way, and a status the reader has not classified stops the run rather than falling into
# a branch by accident.
perl scripts/mutation-report.pl count "$TREE" $GATED > "$WORK/counts.txt"

failures=0

while IFS='|' read -r project survived detected timedout no_coverage mutants excluded; do
    if [ "$project" = TOTAL ]; then
        printf '\n  mutants in this run: %s\n' "$mutants"
        continue
    fi

    printf '\n== %s\n' "$project"
    printf '  detected:       %s (%s of them timed out)\n' "$detected" "$timedout"
    printf '  survivors:      %s\n' "$survived"
    printf '  never executed: %s\n' "$no_coverage"
    printf '  mutants:        %s (detected + survivors + never executed)\n' "$mutants"
    printf '  not counted:    %s (Ignored, CompileError and Pending rows: created, never run)\n' "$excluded"

    # Measuring reports the numbers and stops there: there is no budget to compare them with, and a
    # comparison with one that does not exist would either fail a working run or print a pass for a
    # project nobody has measured.
    [ "$MEASURE" = 0 ] || continue

    # Four fields, because budget_for prints the presence marker first: a three-field read here
    # shifts every number by one and compares survivors against the mutant total, which is a gate
    # that cannot fail.
    read -r budget_present budget_mutants budget_survived budget_uncovored <<<"$(budget_for "$project")"

    printf '  budget:         %s survivors, %s never executed, of %s mutants\n' \
        "$budget_survived" "$budget_uncovored" "$budget_mutants"

    # A shard has to mutate the code its budget was measured over. Both comparisons below count
    # survivors, so a run that tested fewer mutants than the budget records fits inside it whatever
    # those survivors are, and two empty lists agree perfectly: on 2026-12-03 the webhooks shard
    # finished in 3m22s having created no mutants, because its mutate glob pointed at a file that
    # holds none, and this gate would have called that shard within budget. A glob that stops
    # matching after a file moves, a type carried into another project, and code deleted without a
    # new measurement all look the same from here. The shortfall is the failure; the answer is the
    # pair of runs that measures the shard at this commit, not a smaller number in the file.
    if [ "$mutants" -lt "$budget_mutants" ]; then
        printf 'FAIL  %s: this run tested %s mutants and the budget records %s, so the shard is not mutating the code it was measured over\n' \
            "$project" "$mutants" "$budget_mutants" >&2
        failures=1
    fi

    if [ "$survived" -gt "$budget_survived" ]; then
        printf 'FAIL  %s: surviving mutants rose: %s > %s\n' "$project" "$survived" "$budget_survived" >&2
        failures=1
    fi

    if [ "$no_coverage" -gt "$budget_uncovored" ]; then
        printf 'FAIL  %s: mutants no test executed rose: %s > %s\n' "$project" "$no_coverage" "$budget_uncovored" >&2
        failures=1
    fi

    # The identities, not the count. A shard that kills one survivor while a change creates another
    # keeps the number and would keep this gate green, and a count alone says nothing about which two
    # were equivalent and allowed; so the budget lists the mutants it allows and the run has to survive
    # exactly those. The count beside the list is refused when it disagrees with it, because a count
    # nobody can trace to mutants is the number this gate already could not check.
    perl scripts/mutation-report.pl survivors "$TREE" "$project" | sort > "$WORK/survived-$project.txt"
    perl scripts/mutation-report.pl budget-survivors "$BASELINE" "$project" | sort > "$WORK/budget-$project.txt"

    listed=$(grep -c . "$WORK/budget-$project.txt" || true)

    if [ "$listed" -ne "$budget_survived" ]; then
        printf 'FAIL  %s: the budget records %s survivors and lists %s of them, so it cannot be checked\n' \
            "$project" "$budget_survived" "$listed" >&2
        failures=1
    fi

    if ! diff -u "$WORK/budget-$project.txt" "$WORK/survived-$project.txt" > "$WORK/survivors-$project.diff"; then
        printf 'FAIL  %s: the surviving mutants are not the ones the budget records\n' "$project" >&2
        grep -E '^[+-][^+-]' "$WORK/survivors-$project.diff" | sed 's/^/        /' >&2
        failures=1
    fi
done < "$WORK/counts.txt"

if [ "$MEASURE" = 1 ]; then
    printf '\nmeasured, not compared (MUTATION_MEASURE=1): the numbers above are a measurement, not a pass.\n'
    printf 'Write them into %s only from two consecutive runs whose reports agree mutant for\n' "$BASELINE"
    printf 'mutant'
    [ -z "$REPORTS" ] || printf ' — the copies in %s are what to compare' "$REPORTS"
    printf ', and leave the gate to compare the result.\n'
    printf 'Compare two of them with: perl scripts/mutation-report.pl compare <first> <second> <project>\n'
    printf 'A mutant detected on both runs agrees even when one of the two timed out; one detected on\n'
    printf 'one run and surviving on the other does not.\n'
    exit 0
fi

if [ "$failures" -ne 0 ]; then
    printf '\nThe budget in %s is the number this run must not exceed. Kill the mutant with a test,\n' "$BASELINE"
    printf 'or raise the budget in the same change and say in the message why the extra survivor is\n'
    printf 'acceptable — a budget that moves silently is the hand-run step this gate replaced.\n' >&2
    exit 1
fi

printf '\nmutation survivors within budget: %s\n' "$GATED"

if [ -n "$UNBUDGETED" ]; then
    printf 'not gated, no budget: %s\n' "$UNBUDGETED"
    printf '  measure one with: MUTATION_MEASURE=1 MUTATION_PROJECTS="%s" bash ./scripts/mutation.sh\n' "$UNBUDGETED"
fi
