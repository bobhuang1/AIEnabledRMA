#!/usr/bin/env bash
#
# A line-by-line red-first check: put one mutant into a source file, rebuild the project it lives in,
# and run only the test that is supposed to pin it. A failing test is the proof; a passing one means
# the mutant was never pinned, whatever the report said.
#
# Why it exists: a mutation report's survivor list is a number, and turning "28 killed" into something
# a reviewer can rerun took a harness kept in a temporary directory. This is that harness, with the
# rows committed beside it in mutation/trials/. Each row is one mutant from a Stryker report: the line
# it sits on, the text it replaces, the replacement, and the test that is supposed to fail.
#
# Usage:
#   scripts/mutation-trial.sh mutation/trials/policy-boundaries-and-matching.txt
#   scripts/mutation-trial.sh --check mutation/trials/policy-strings-and-statements.txt
#
#   --check          resolve every row against the file and report, without docker or a rebuild
#   --file <path>    the source file being mutated      (default: the list's own header)
#   --project <path> the project that file belongs to   (default: the list's own header)
#   --control <name> the test class run once on the unmutated file at the end
#   --log <path>     where the per-mutant log goes      (default: a temporary file)
#
# A list can name the three things it needs, so the command that runs it is not a second copy of them
# that goes stale beside it:
#   # trial: file src/AIEnabledRma.Domain/Triage/ScopeGuard.cs
#   # trial: project src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj
#   # trial: control ScopeGuardTests
# What that list is mutated against is then read from the list, and `scripts/mutation-trials.sh` - the
# driver that runs every list - refuses one that names nothing rather than running it against the
# defaults below, which are the policy evaluator this harness was first written for.
#
# Row format, one mutant per line, fields separated by @:
#   <line>@<text in that line>@<replacement>@<test name>
# `@` is the separator because replacements are often `||`, which a pipe-separated row cannot carry. A
# blank replacement deletes the text, which is how a statement mutation is written. Lines starting
# with # and blank lines are ignored, and the test name is matched with `--filter
# FullyQualifiedName~<name>`, so a class name runs that class.
#
# Exit status:
#   0  every row resolved, every mutant was killed, and the unmutated file passes the control run
#   1  a mutant survived, a row did not resolve, a build failed, the control run failed, or the run
#      produced fewer results than rows — a log that looks complete is not a complete run
#
# The file is restored after every mutant and by an EXIT trap. If the machine dies mid-run the file is
# left mutated: `git checkout -- <file>` puts it back before anything else is built.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
NUGET_VOLUME=${NUGET_VOLUME:-rma-verify-all-nuget}
TESTS_PROJECT=tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj

FILE=""
PROJECT=""
CONTROL=""
MODE=run
LIST=""
LOG=""

usage() {
    sed -n '2,40p' "$0"
}

fail() {
    printf 'FAIL  %s\n' "$1" >&2

    if [ -n "${2:-}" ]; then
        printf '        %s\n' "$2" >&2
    fi

    exit 1
}

while [ $# -gt 0 ]; do
    case "$1" in
        --check) MODE=check; shift ;;
        --file) FILE=$2; shift 2 ;;
        --project) PROJECT=$2; shift 2 ;;
        --control) CONTROL=$2; shift 2 ;;
        --log) LOG=$2; shift 2 ;;
        -h|--help) usage; exit 0 ;;
        -*) fail "trial" "unknown option $1" ;;
        *)
            [ -z "$LIST" ] || fail "trial" "one mutant list at a time"
            LIST=$1
            shift
            ;;
    esac
done

[ -n "$LIST" ] || { usage >&2; exit 1; }
[ -f "$LIST" ] || fail "trial" "$LIST does not exist"

# What the list is mutated against: its own header first, the option over it, and the policy evaluator
# for a list that names neither - the temporary lists the suite writes for a single check rely on that
# last fallback, and the driver refuses a committed list that leaves it to the default.
header_value() {
    sed -n "s/^# trial: $1 //p" "$LIST" | head -n 1
}

FILE=${FILE:-$(header_value file)}
PROJECT=${PROJECT:-$(header_value project)}
CONTROL=${CONTROL:-$(header_value control)}

FILE=${FILE:-src/AIEnabledRma.Domain/Rules/RmaPolicyEvaluator.cs}
PROJECT=${PROJECT:-src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj}
CONTROL=${CONTROL:-RmaPolicyEvaluatorTests}

[ -f "$FILE" ] || fail "trial" "$FILE does not exist"
[ -f "$PROJECT" ] || fail "trial" "$PROJECT does not exist"

ROW_COUNT=$(grep -cvE '^(#|$)' "$LIST" || true)
[ "${ROW_COUNT:-0}" -gt 0 ] || fail "trial" "$LIST has no mutants in it"

# Every row has to point at text that is still on that line: after the file moves, a trial that did
# not check this reports rows it never applied.
resolve_rows() {
    local number=0 line old new test text
    while IFS='@' read -r line old new test; do
        case "$line" in
            '#'*|'') continue ;;
        esac

        number=$((number + 1))

        if [ -z "${test:-}" ]; then
            printf '  row %s: no test name\n' "$number" >&2
            return 1
        fi

        text=$(sed -n "${line}p" "$FILE")

        if [ -z "$text" ]; then
            printf '  row %s: %s has no line %s\n' "$number" "$FILE" "$line" >&2
            return 1
        fi

        case "$text" in
            *"$old"*) ;;
            *)
                printf '  row %s: line %s does not contain: %s\n' "$number" "$line" "$old" >&2
                return 1
                ;;
        esac
    done < "$LIST"
}

if [ "$MODE" = check ]; then
    resolve_rows || fail "check" "$LIST has a row that $FILE no longer matches"

    printf 'resolved %s row(s) against %s\n' "$ROW_COUNT" "$FILE"
    exit 0
fi

command -v docker >/dev/null 2>&1 || fail "trial" "docker is required to run the mutants"
resolve_rows || fail "trial" "run with --check to see which row does not match $FILE"

winpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

[ -n "$LOG" ] || LOG=$(mktemp)
: > "$LOG"
printf 'file %s\nproject %s\ncontrol %s\nlist %s\n\n' "$FILE" "$PROJECT" "$CONTROL" "$LIST" >> "$LOG"

printf '== building %s once, so a mutated assembly has a test host to run in\n' "$TESTS_PROJECT"

MSYS_NO_PATHCONV=1 docker run --rm -i \
    -v "$(winpath "$PWD"):/build" \
    -v "$NUGET_VOLUME:/root/.nuget/packages" \
    -w /build -e DOTNET_gcServer=0 \
    "$SDK_IMAGE" bash -lc "dotnet build $TESTS_PROJECT -warnaserror -m:1 -v q" \
    || fail "trial" "the test project does not build"

TEST_ASSEMBLY=$(ls -d "$(dirname "$TESTS_PROJECT")"/bin/Debug/*/AIEnabledRma.Tests.dll 2>/dev/null | head -1 || true)
[ -n "$TEST_ASSEMBLY" ] || fail "trial" "no built test assembly under $(dirname "$TESTS_PROJECT")/bin/Debug"
TESTS_BIN=$(dirname "$TEST_ASSEMBLY")

PRISTINE=$(mktemp)
cp "$FILE" "$PRISTINE"
restore() {
    cp "$PRISTINE" "$FILE"
}
trap 'restore; rm -f "$PRISTINE"' EXIT

# One container per mutant: apply, rebuild the mutated project only, put that assembly where the test
# host reads it, and run the one test. The verdict is the single RESULT= line.
run_mutant() {
    MSYS_NO_PATHCONV=1 docker run --rm -i \
        -v "$(winpath "$PWD"):/build" \
        -v "$NUGET_VOLUME:/root/.nuget/packages" \
        -w /build -e DOTNET_gcServer=0 \
        -e TRIAL_FILE="/build/$FILE" \
        -e TRIAL_PROJECT="/build/$PROJECT" \
        -e TRIAL_TESTS_PROJECT="/build/$TESTS_PROJECT" \
        -e TRIAL_TESTS_BIN="/build/$TESTS_BIN" \
        -e TRIAL_LINE="$1" -e TRIAL_OLD="$2" -e TRIAL_NEW="$3" -e TRIAL_TEST="$4" \
        "$SDK_IMAGE" bash -s <<'INNER'
set -uo pipefail

L=$TRIAL_LINE O=$TRIAL_OLD N=$TRIAL_NEW perl -i -pe \
    'BEGIN{$l=$ENV{L};$o=$ENV{O};$n=$ENV{N}} if ($.==$l){$i=index($_,$o); die "no match\n" if $i<0; substr($_,$i,length($o))=$n}' \
    "$TRIAL_FILE" || { echo "RESULT=APPLY-FAILED"; exit 0; }

if ! dotnet build "$TRIAL_PROJECT" -m:1 -v q -clp:ErrorsOnly > /tmp/trial-build.log 2>&1; then
    echo "RESULT=BUILD-FAILED"
    tail -3 /tmp/trial-build.log
    exit 0
fi

assembly=$(basename "$TRIAL_PROJECT" .csproj).dll
built=$(ls "$(dirname "$TRIAL_PROJECT")"/bin/Debug/*/"$assembly" 2>/dev/null | head -1)

if [ -z "$built" ]; then
    echo "RESULT=BUILD-FAILED"
    echo "no $assembly under $(dirname "$TRIAL_PROJECT")/bin/Debug"
    exit 0
fi

cp "$built" "$TRIAL_TESTS_BIN/" || { echo "RESULT=ERROR"; exit 0; }

out=$(dotnet test "$TRIAL_TESTS_PROJECT" --no-build --filter "FullyQualifiedName~$TRIAL_TEST" 2>&1)

if printf '%s' "$out" | grep -q '^Passed!'; then
    echo "RESULT=SURVIVED"
elif printf '%s' "$out" | grep -q '^Failed!'; then
    echo "RESULT=KILLED"
else
    echo "RESULT=ERROR"
    printf '%s\n' "$out" | tail -4
fi
INNER
}

# The unmutated file has to pass the same test class, or the trial measured a broken tree.
run_control() {
    MSYS_NO_PATHCONV=1 docker run --rm -i \
        -v "$(winpath "$PWD"):/build" \
        -v "$NUGET_VOLUME:/root/.nuget/packages" \
        -w /build -e DOTNET_gcServer=0 \
        -e TRIAL_PROJECT="/build/$PROJECT" \
        -e TRIAL_TESTS_PROJECT="/build/$TESTS_PROJECT" \
        -e TRIAL_TESTS_BIN="/build/$TESTS_BIN" \
        -e TRIAL_CONTROL="$CONTROL" \
        "$SDK_IMAGE" bash -s <<'INNER'
set -uo pipefail

if ! dotnet build "$TRIAL_PROJECT" -m:1 -v q -clp:ErrorsOnly > /tmp/trial-control-build.log 2>&1; then
    echo "RESULT=BUILD-FAILED"
    tail -3 /tmp/trial-control-build.log
    exit 0
fi

assembly=$(basename "$TRIAL_PROJECT" .csproj).dll
built=$(ls "$(dirname "$TRIAL_PROJECT")"/bin/Debug/*/"$assembly" 2>/dev/null | head -1)
[ -n "$built" ] || { echo "RESULT=BUILD-FAILED"; exit 0; }
cp "$built" "$TRIAL_TESTS_BIN/" || { echo "RESULT=ERROR"; exit 0; }

dotnet test "$TRIAL_TESTS_PROJECT" --no-build --filter "FullyQualifiedName~$TRIAL_CONTROL" 2>&1 | tail -3
INNER
}

number=0
killed=0
survived=0
other=0

while IFS='@' read -r line old new test; do
    case "$line" in
        '#'*|'') continue ;;
    esac

    number=$((number + 1))
    restore

    result=$(run_mutant "$line" "$old" "$new" "$test" 2>&1 | tr -d '\r' || true)
    verdict=$(printf '%s\n' "$result" | sed -n 's/^RESULT=//p' | head -1)

    printf '%2s/%-2s line %-4s %-46s %s\n' \
        "$number" "$ROW_COUNT" "$line" "$test" "${verdict:-NO-RESULT}"
    printf 'line %s | %s | %s | %s | %s\n' \
        "$line" "$old" "$new" "$test" "${verdict:-NO-RESULT}" >> "$LOG"
    printf '%s\n' "$result" | grep -v '^RESULT=' >> "$LOG" || true

    case "${verdict:-}" in
        KILLED) killed=$((killed + 1)) ;;
        SURVIVED) survived=$((survived + 1)) ;;
        *) other=$((other + 1)) ;;
    esac
done < "$LIST"

restore

printf '\n== control: %s on the unmutated %s\n' "$CONTROL" "$FILE"
control_out=$(run_control 2>&1 | tr -d '\r' || true)
printf '%s\n' "$control_out" >> "$LOG"
printf '%s\n' "$control_out"

printf '\n== %s: %s row(s), %s killed, %s survived, %s without a verdict\n' \
    "$LIST" "$ROW_COUNT" "$killed" "$survived" "$other"
printf '   log: %s\n' "$LOG"

if [ "$number" -ne "$ROW_COUNT" ]; then
    fail "trial" "$ROW_COUNT row(s) in $LIST but $number were run: a short log is not a complete run"
fi

if [ "$survived" -ne 0 ] || [ "$other" -ne 0 ]; then
    fail "trial" "$survived row(s) survived and $other row(s) produced no verdict; see $LOG"
fi

if ! printf '%s' "$control_out" | grep -q '^Passed!'; then
    fail "trial" "the unmutated $FILE does not pass $CONTROL"
fi

printf '\nevery row killed its mutant, and the unmutated file is green\n'
