#!/usr/bin/env bash
#
# Mutation testing over the code where a wrong branch is a wrong decision: the policy evaluator, the
# operator and payment operations, and the redactor. Run nightly by .github/workflows/mutation.yml.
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
# Exit status:
#   0  survivors at or below the budget in mutation/baseline.json — or, measuring, every project
#      finished and its report was counted (a measurement is not a pass, and says so)
#   1  a survivor count rose (or the run could not be counted at all)
#
# Requirements: docker. Stryker runs inside the pinned SDK image, the same way every other gate here
# runs, and needs a PostgreSQL for the live suites that cover the operations.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector:pg16}
NETWORK=rma-mutation
DATABASE=rma-mutation-pg
BASELINE=mutation/baseline.json
WORK=$(mktemp -d)
TREE="$WORK/tree"
# One project per concern rather than one for the whole Domain assembly. A mutant pays for its own
# rebuild and then the whole test filter again, and the measured filter is not spread evenly: six
# classes are 92% of it (WebhookDedupeTests 56 s, PaymentAuditTests 23 s, WebWizardTests 21 s,
# RequestConcurrencyTests 13 s, PaymentReconciliationTests 9 s, RetentionPruneTests 6 s) while the 25
# policy tests cost 0.1 s. Sharded, a policy mutant stops paying for a web host boot it cannot
# reach. Sharding does not make a run affordable: the mutated assembly is still rebuilt for every
# mutant (190 s measured on the development VM), so even the cheapest shard is hours there, and a
# shard is split because its report can then be attributed, checked and budgeted on its own.
PROJECTS=${MUTATION_PROJECTS:-"domain-policy domain-operations domain-payment domain-retention domain-webhooks privacy"}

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

command -v docker >/dev/null 2>&1 || fail "mutation" "docker is required"
[ -f "$BASELINE" ] || fail "mutation" "$BASELINE is missing: the run has nothing to compare against"

# A budget is a measurement or it is nothing. This file used to hold 9999 for both numbers: a value no
# run can reach, so the comparison below could never fail and the nightly job reported a pass without
# ever having measured anything. Each project therefore records the mutant total its budget was taken
# from, and a budget larger than that total is refused here rather than noticed in a review.
#
# The budgets are per project rather than one pair for everything: the privacy project is measured and
# the five domain shards are not yet, and a single pair of numbers could not say which of them produced it.
# A project with no entry is refused before anything starts, because the alternative is comparing its
# survivors with another project's measurement and calling that a pass.
budget_field() { python -c "import json;print(json.load(open('$BASELINE')).get('$1',''))"; }

# "mutants survivors noCoverage" for one project, or an empty line when it has no entry.
budget_for() {
    python - "$BASELINE" "$1" <<'PY'
import json
import sys

document = json.load(open(sys.argv[1], encoding="utf-8"))
entry = (document.get("projects") or {}).get(sys.argv[2])

if entry:
    print(entry.get("mutants", ""), entry.get("survivors", ""), entry.get("noCoverage", ""))
PY
}

for project in $PROJECTS; do
    [ -f "mutation/stryker-$project.json" ] || fail "mutation" "no config for '$project' (mutation/stryker-$project.json)"
done

# The budget checks come before anything is started, and not at all while measuring: a measurement is
# the run a budget is taken from, so requiring a budget first would refuse the only run that can
# produce one. Everything else is shared, because a measurement counted by some other rule would not
# be the number the gate later compares.
if [ "$MEASURE" = 0 ]; then
    budget_measured=$(budget_field measured)

    [ -n "$budget_measured" ] || fail "mutation" "$BASELINE records no measurement date, so its budgets are nobody's measurement"

    for project in $PROJECTS; do
        read -r budget_mutants budget_survived budget_uncovored <<<"$(budget_for "$project")"

        case "$budget_mutants" in
            ''|*[!0-9]*) fail "mutation" "$BASELINE has no measured mutant total for '$project' (projects.$project.mutants): a project without a budget cannot be compared, and a placeholder that passes is what this file exists to prevent" ;;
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
    done

    printf '\n== mutation: %s, budget in %s\n' "$PROJECTS" "$BASELINE"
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

for project in $PROJECTS; do
    config="mutation/stryker-$project.json"

    printf '\n-- %s: %s\n' "$project" "$config"

    if ! MSYS_NO_PATHCONV=1 docker run --rm --network "$NETWORK" \
        -v "$(winpath "$TREE"):/src" \
        -v rma-verify-all-nuget:/root/.nuget/packages \
        -w /src/tests/AIEnabledRma.Tests \
        -e "RMA_TEST_CONNECTION=Host=$DATABASE;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword" \
        "$SDK_IMAGE" bash -lc "
            set -euo pipefail
            dotnet tool restore >/dev/null
            dotnet stryker -f /src/$config --output /src/mutation-reports/$project --verbosity warning
        "; then
        fail "$project" "stryker did not finish"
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
python - "$TREE" "$PROJECTS" <<'PY' > "$WORK/counts.txt"
import json
import pathlib
import sys

tree = pathlib.Path(sys.argv[1])
projects = sys.argv[2].split()

total_mutants = 0

for project in projects:
    reports = sorted(tree.glob(f"mutation-reports/{project}/**/*.json"))
    if not reports:
        raise SystemExit(f"no JSON report for {project} under mutation-reports/{project}")

    report = json.loads(reports[-1].read_text(encoding="utf-8"))

    survived = 0
    killed = 0
    no_coverage = 0
    mutants = 0
    files = 0

    for path, entry in report.get("files", {}).items():
        files += 1
        for mutant in entry.get("mutants", []):
            status = mutant.get("status")
            mutants += 1
            if status == "Survived":
                survived += 1
            elif status == "Killed":
                killed += 1
            elif status == "NoCoverage":
                no_coverage += 1

    if files == 0:
        raise SystemExit(f"the reports for {project} covered no files, so nothing was mutated")

    total_mutants += mutants
    print(f"{project}|{survived}|{killed}|{no_coverage}|{mutants}")

print(f"TOTAL|0|0|0|{total_mutants}")
PY

failures=0

while IFS='|' read -r project survived killed no_coverage mutants; do
    if [ "$project" = TOTAL ]; then
        printf '\n  mutants in this run: %s\n' "$mutants"
        continue
    fi

    printf '\n== %s\n' "$project"
    printf '  killed:         %s\n' "$killed"
    printf '  survivors:      %s\n' "$survived"
    printf '  never executed: %s\n' "$no_coverage"
    printf '  mutants:        %s\n' "$mutants"

    # Measuring reports the numbers and stops there: there is no budget to compare them with, and a
    # comparison with one that does not exist would either fail a working run or print a pass for a
    # project nobody has measured.
    [ "$MEASURE" = 0 ] || continue

    read -r budget_mutants budget_survived budget_uncovored <<<"$(budget_for "$project")"

    printf '  budget:         %s survivors, %s never executed, of %s mutants\n' \
        "$budget_survived" "$budget_uncovored" "$budget_mutants"

    if [ "$survived" -gt "$budget_survived" ]; then
        printf 'FAIL  %s: surviving mutants rose: %s > %s\n' "$project" "$survived" "$budget_survived" >&2
        failures=1
    fi

    if [ "$no_coverage" -gt "$budget_uncovored" ]; then
        printf 'FAIL  %s: mutants no test executed rose: %s > %s\n' "$project" "$no_coverage" "$budget_uncovored" >&2
        failures=1
    fi
done < "$WORK/counts.txt"

if [ "$MEASURE" = 1 ]; then
    printf '\nmeasured, not compared (MUTATION_MEASURE=1): the numbers above are a measurement, not a pass.\n'
    printf 'Write them into %s only from two consecutive runs whose reports agree mutant for\n' "$BASELINE"
    printf 'mutant'
    [ -z "$REPORTS" ] || printf ' — the copies in %s are what to compare' "$REPORTS"
    printf ', and leave the gate to compare the result.\n'
    exit 0
fi

if [ "$failures" -ne 0 ]; then
    printf '\nThe budget in %s is the number this run must not exceed. Kill the mutant with a test,\n' "$BASELINE"
    printf 'or raise the budget in the same change and say in the message why the extra survivor is\n'
    printf 'acceptable — a budget that moves silently is the hand-run step this gate replaced.\n' >&2
    exit 1
fi

printf '\nmutation survivors within budget\n'
