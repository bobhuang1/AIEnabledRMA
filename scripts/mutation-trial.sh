#!/usr/bin/env bash
#
# A line-by-line red-first check: put one mutant into a source file, rebuild the project it lives in,
# and run only the test that is supposed to pin it. A failing test is the proof; a passing one means
# the mutant was never pinned, whatever the report said. That holds only if the build actually recompiled
# the mutation: each row compares the assembly its test host loaded with the one the run started from and
# reports UNCHANGED when they are identical, because a build that skipped the mutated source is not a
# survivor about that mutant.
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
# TRIAL_TIMEOUT=<seconds> bounds each docker run - the one-time build, each mutant's, and the control's
# (default 600). A row whose test host never answers is reported TIMEOUT and fails the run, rather than
# holding the job until its ceiling with every later list unrun.
#
# A row writes build output as well as the source: the mutated project's assembly, and the copy of it the
# row puts in the test host's bin. A container killed by the bound can leave either half-written, and the
# next row's `--no-build` host would load it and report a verdict about bytes no test built, so both are
# put back with the source file. A build that times out has no pristine copy to restore and removes its
# output instead.
#
# Stopped from outside - a cancelled job, a Ctrl-C, a `timeout` around this script, the driver's per-list
# ceiling - the run exits through the same cleanup: both containers are removed and the source file and
# assemblies are settled back to the bytes the run started with. Stopped before the build has finished, there
# is nothing to settle back to and the Debug output it had begun writing is removed instead. Bash runs an
# EXIT trap on a signal only when it has a handler for that signal, so INT, TERM and HUP are trapped into an
# exit rather than left to kill the shell. A cleanup that cannot put the tree back prints FAIL and exits
# non-zero, because a green run over a mutated assembly is the outcome that trap exists to prevent.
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
#   1  a mutant survived, a build left the assembly unchanged, a row did not resolve, a build failed, the
#      control run failed, or the run produced fewer results than rows — a log that looks complete is not
#      a complete run
#
# The file and the two assemblies are restored after every mutant and by an EXIT trap. A trap cannot run if
# the machine dies or the process is killed outright, and then all three still hold the mutant: `git checkout --
# <file>` puts the source back, but the assemblies are untracked, so remove them too - the mutated project's
# build output and the copy of it in the test host's bin - before anything else is built, or a later
# `--no-build` run loads the mutant from the test host's bin.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
NUGET_VOLUME=${NUGET_VOLUME:-rma-verify-all-nuget}
TESTS_PROJECT=tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj

# A row builds, applies, rebuilds and runs one filtered test, which takes about half a minute here and about
# a minute for the first row of a list; ten minutes is ten times the slowest row measured (60 s, 2026-12-07),
# so the bound only fires on a test host that never answers. Without it a hanging row holds the job until its ceiling and every list after it never
# runs, which is the loss the driver's "keep going" exists to prevent, arriving through the row. The
# one-time build in front of the rows is under the same bound, because it is the one step that runs
# before any row can time out.
TRIAL_TIMEOUT=${TRIAL_TIMEOUT:-600}

# A row that hangs produces its own TIMEOUT verdict at TRIAL_TIMEOUT, but a list can also stop producing
# verdicts altogether - a docker call that outlives its timeout, a settle that never returns - and then its
# ceiling is the only thing left, which is hours for the 69-row list. This clock is reset by every row verdict
# and checked before the next row: STALL_TIMEOUT without one stops the list, so the job's remaining time is
# spent on the lists after it instead. The default is above the row bound, so a row killed at its own bound
# still reports TIMEOUT rather than reading as a stall; a shorter interval stops the list instead.
# MUTATION_TRIALS_STALL_TIMEOUT overrides it, the way MUTATION_TRIALS_LIST_TIMEOUT overrides the ceiling.
STALL_TIMEOUT=${MUTATION_TRIALS_STALL_TIMEOUT:-900}

# Every row's seconds are printed with its verdict and written to the log, and the summary names the build and
# the slowest row. The bounds here and in the driver are multiples of a row measured by hand once (about 29 s);
# a multiple of a hand measurement cannot be re-read when the machine, the project or the tests change, and a
# run that prints its own seconds can be.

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

# Refused rather than run unbounded: a machine without `timeout` answers every row eventually, and the
# row it cannot answer is the one that takes the job with it.
command -v timeout >/dev/null 2>&1 || fail "trial" "timeout is required: a row whose test host hangs has to fail in bounded time"

resolve_rows || fail "trial" "run with --check to see which row does not match $FILE"

# Docker runs as root by default, so the build output and the in-place edit become root-owned on a
# Linux runner. The host-side restore then cannot overwrite them: cp fails with "Permission denied"
# before the next row starts. Run the containers as the checkout's own user on Linux and keep the
# NuGet cache in one volume that user can write. On Windows Docker Desktop maps the bind mount to
# the host user already, so the calls stay as they were there.
RUN_AS=()
NUGET_MOUNT=(-v "$NUGET_VOLUME:/root/.nuget/packages")

if [ "$(uname -s)" = Linux ]; then
    HOST_UID=$(id -u)
    HOST_GID=$(id -g)

    if [ "$HOST_UID" != 0 ]; then
        docker run --rm -v "$NUGET_VOLUME:/nuget" "$SDK_IMAGE" \
            bash -lc "chown -R $HOST_UID:$HOST_GID /nuget" >/dev/null \
            || fail "trial" "could not make the NuGet volume writable for uid $HOST_UID"

        RUN_AS=(--user "$HOST_UID:$HOST_GID")
        NUGET_MOUNT=(-v "$NUGET_VOLUME:/nuget" -e NUGET_PACKAGES=/nuget -e HOME=/tmp)
    fi
fi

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

# Every container this run starts is named, because `timeout` kills the client and not the container the
# client started: the daemon keeps it alive, and it can still write the file a row mutated after the file has
# been put back. Measured 2026-12-07: a row killed after one second left `ScopeGuardVocabulary.cs` with its
# null guard deleted, and the next run could not resolve a row against it.
BUILD_CONTAINER="rma-trial-build-$$"
CONTAINER="rma-trial-$$"

# Nothing to put back until the build has produced the files the snapshots copy; until then a kill has only
# containers to stop. STOPPED says the run was killed rather than ended, which is the difference between
# leaving the build's output alone and removing what it had begun writing.
SNAPSHOTS=""
STOPPED=""

# Every project's Debug output. A killed build has no pristine copy to put back to, and an incremental build
# reads a truncated assembly as up to date and copies it into the test host, so the output is removed and the
# next run builds it again. Every project under src/ and tests/, because which of them the killed build had
# already written is not something this can know.
drop_debug_output() {
    for project in src/*/*.csproj tests/*/*.csproj; do
        rm -rf "$(dirname "$project")/bin/Debug" "$(dirname "$project")/obj/Debug"
    done
}

cleanup() {
    # The status that triggered this exit is the one the run reports, unless the restore below fails: a trap
    # that prints FAIL and leaves the status at 0 reports a green run over a mutated assembly.
    local status=$?

    timeout 30 docker rm -f "$CONTAINER" "$BUILD_CONTAINER" >/dev/null 2>&1 || true

    if [ -n "$SNAPSHOTS" ]; then
        # The verified restore, not one `cp`: the container can still be writing when the signal arrives.
        if ! settle; then
            printf 'FAIL  trial\n        killed before the tree could be put back: %s or its assemblies may still hold a mutant\n' "$FILE" >&2
            status=1
        fi

        rm -rf "$PRISTINE" "$BUILD_PRISTINE"
    elif [ -n "$STOPPED" ]; then
        drop_debug_output
    fi

    exit "$status"
}

trap cleanup EXIT
trap 'STOPPED=1; exit 130' INT
trap 'STOPPED=1; exit 143' TERM HUP

# The one build every row's test host starts from, bounded like a row: a restore or a compiler that never
# answers is the whole job too, and a bound the rows alone carry never gets to fire in front of them.
RUN_START=$SECONDS
printf '== building %s once, so a mutated assembly has a test host to run in\n' "$TESTS_PROJECT"

build_status=0
MSYS_NO_PATHCONV=1 timeout "$TRIAL_TIMEOUT" docker run --rm -i --name "$BUILD_CONTAINER" \
    ${RUN_AS[@]+"${RUN_AS[@]}"} \
    -v "$(winpath "$PWD"):/build" \
    "${NUGET_MOUNT[@]}" \
    -w /build -e DOTNET_gcServer=0 \
    "$SDK_IMAGE" bash -lc "dotnet build $TESTS_PROJECT -warnaserror -m:1 -v q" \
    || build_status=$?

if [ "$build_status" = 124 ]; then
    timeout 30 docker rm -f "$BUILD_CONTAINER" >/dev/null 2>&1 || true

    # No pristine output to put back to yet, and an incremental build reads a truncated assembly as up to
    # date - including the mutated project's, which is the file a row copies into the test host - so the Debug
    # output of every project in the tree is removed.
    drop_debug_output

    fail "trial" "the test project did not build within ${TRIAL_TIMEOUT}s; the Debug output of the projects in the tree was removed rather than left half-written"
fi

[ "$build_status" = 0 ] || fail "trial" "the test project does not build"

BUILD_SECONDS=$((SECONDS - RUN_START))
printf '== built in %ss\n' "$BUILD_SECONDS"

# The build is the first thing a row waits for, and it is a progress point of its own.
last_verdict=$SECONDS

TEST_ASSEMBLY=$(ls -d "$(dirname "$TESTS_PROJECT")"/bin/Debug/*/AIEnabledRma.Tests.dll 2>/dev/null | head -1 || true)
[ -n "$TEST_ASSEMBLY" ] || fail "trial" "no built test assembly under $(dirname "$TESTS_PROJECT")/bin/Debug"
TESTS_BIN=$(dirname "$TEST_ASSEMBLY")

# The two build outputs a row writes: the mutated project's own assembly, which its build replaces, and the
# copy of it the row puts in the test host's bin, which is the file a `--no-build` run loads. Both are kept
# beside the source file, because a container killed by the bound can leave either half-written.
ASSEMBLY=$(basename "$PROJECT" .csproj).dll
PROJECT_ASSEMBLY=$(ls "$(dirname "$PROJECT")"/bin/Debug/*/"$ASSEMBLY" 2>/dev/null | head -1 || true)
[ -n "$PROJECT_ASSEMBLY" ] || fail "trial" "no $ASSEMBLY under $(dirname "$PROJECT")/bin/Debug to put back after a row"

PRISTINE=$(mktemp)
cp "$FILE" "$PRISTINE"

BUILD_PRISTINE=$(mktemp -d)
cp "$PROJECT_ASSEMBLY" "$BUILD_PRISTINE/project.dll"
cp "$TESTS_BIN/$ASSEMBLY" "$BUILD_PRISTINE/tests.dll" \
    || fail "trial" "no $ASSEMBLY in $TESTS_BIN to put back after a row"

restore() {
    cp "$PRISTINE" "$FILE"
    cp "$BUILD_PRISTINE/project.dll" "$PROJECT_ASSEMBLY"
    cp "$BUILD_PRISTINE/tests.dll" "$TESTS_BIN/$ASSEMBLY"
}

settle() {
    # A wedged docker client is the one step here that can hang without a verdict; the remove is bounded
    # like the rest of the run rather than left to the list's ceiling.
    timeout 30 docker rm -f "$CONTAINER" >/dev/null 2>&1 || true

    for _ in $(seq 1 10); do
        if cmp -s "$PRISTINE" "$FILE" \
            && cmp -s "$BUILD_PRISTINE/project.dll" "$PROJECT_ASSEMBLY" \
            && cmp -s "$BUILD_PRISTINE/tests.dll" "$TESTS_BIN/$ASSEMBLY"; then
            return 0
        fi

        restore
        sleep 1
    done

    return 1
}

# From here a kill has something to put back; before it, the cleanup only had containers to stop.
SNAPSHOTS=1

# One container per mutant: apply, rebuild the mutated project only, put that assembly where the test
# host reads it, and run the one test. The verdict is the single RESULT= line.
run_mutant() {
    local row_budget=$1
    shift

    MSYS_NO_PATHCONV=1 timeout "$row_budget" docker run --rm -i --name "$CONTAINER" \
        ${RUN_AS[@]+"${RUN_AS[@]}"} \
        -v "$(winpath "$PWD"):/build" \
        "${NUGET_MOUNT[@]}" \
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
    MSYS_NO_PATHCONV=1 timeout "$TRIAL_TIMEOUT" docker run --rm -i --name "$CONTAINER" \
        ${RUN_AS[@]+"${RUN_AS[@]}"} \
        -v "$(winpath "$PWD"):/build" \
        "${NUGET_MOUNT[@]}" \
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
unchanged=0
other=0
slowest_seconds=0
slowest_row=""

while IFS='@' read -r line old new test; do
    case "$line" in
        '#'*|'') continue ;;
    esac

    number=$((number + 1))
    restore
    row_start=$SECONDS

    # The progress clock, checked before the row starts: a list that has not produced a verdict for
    # STALL_TIMEOUT is stopped here, and the row it is about to run gets the smaller of its own bound and
    # what is left of the interval, so a hang is cut at the interval rather than at the row bound.
    stall_left=$((STALL_TIMEOUT - (SECONDS - last_verdict)))
    if [ "$stall_left" -le 0 ]; then
        fail "trial" "no row verdict in ${STALL_TIMEOUT}s; the list was stopped so the job's remaining time is not spent on it"
    fi

    row_budget=$TRIAL_TIMEOUT
    [ "$stall_left" -lt "$row_budget" ] && row_budget=$stall_left

    # `timeout` inside the function reports 124 when it kills the container, and that is a verdict of
    # its own rather than an empty result: the row has no answer because its test host has none. A 124 at
    # the stall budget is not that verdict - the row was cut before its own bound - so the list stops.
    if result=$(run_mutant "$row_budget" "$line" "$old" "$new" "$test" 2>&1 | tr -d '\r'); then
        verdict=$(printf '%s\n' "$result" | sed -n 's/^RESULT=//p' | head -1)
    elif [ "${PIPESTATUS[0]}" = 124 ]; then
        if [ "$row_budget" -lt "$TRIAL_TIMEOUT" ]; then
            settle || fail "trial" "the list stalled and the tree could not be put back afterwards"
            fail "trial" "no row verdict in ${STALL_TIMEOUT}s; the list was stopped so the job's remaining time is not spent on it"
        fi

        verdict=TIMEOUT
        result="no verdict: killed after ${TRIAL_TIMEOUT}s"
        settle || fail "trial" "the row timed out and the tree could not be put back afterwards"
    else
        verdict=$(printf '%s\n' "$result" | sed -n 's/^RESULT=//p' | head -1)
    fi

    # A verdict is about the mutant only if the build actually compiled it. An incremental build whose
    # up-to-date check skipped the mutated file leaves the pristine assembly the row copied into the test
    # host, and a passing test then reads as an unpinned mutant. The row compares what its test host loaded
    # with the copy the run started from and reports UNCHANGED rather than either verdict.
    if [ "${verdict:-}" = KILLED ] || [ "${verdict:-}" = SURVIVED ]; then
        if cmp -s "$TESTS_BIN/$ASSEMBLY" "$BUILD_PRISTINE/tests.dll"; then
            verdict=UNCHANGED
            result="the assembly is byte-for-byte the unmutated one: the build did not recompile the mutated source"
        fi
    fi

    row_seconds=$((SECONDS - row_start))

    if [ "$row_seconds" -gt "$slowest_seconds" ]; then
        slowest_seconds=$row_seconds
        slowest_row="line $line ($test)"
    fi

    printf '%2s/%-2s line %-4s %-46s %s %ss\n' \
        "$number" "$ROW_COUNT" "$line" "$test" "${verdict:-NO-RESULT}" "$row_seconds"
    printf 'line %s | %s | %s | %s | %s | %ss\n' \
        "$line" "$old" "$new" "$test" "${verdict:-NO-RESULT}" "$row_seconds" >> "$LOG"
    printf '%s\n' "$result" | grep -v '^RESULT=' >> "$LOG" || true

    case "${verdict:-}" in
        KILLED) killed=$((killed + 1)) ;;
        SURVIVED) survived=$((survived + 1)) ;;
        UNCHANGED) unchanged=$((unchanged + 1)) ;;
        *) other=$((other + 1)) ;;
    esac

    last_verdict=$SECONDS
done < "$LIST"

# Not a plain restore: the row that timed out is the one whose container can still be writing, so the
# file is checked against the bytes the run started with before the control run reads it.
settle || fail "trial" "the tree could not be put back after the last row"

printf '\n== control: %s on the unmutated %s\n' "$CONTROL" "$FILE"

if control_out=$(run_control 2>&1 | tr -d '\r'); then
    :
elif [ "${PIPESTATUS[0]}" = 124 ]; then
    control_out="RESULT=TIMEOUT after ${TRIAL_TIMEOUT}s"
    settle || fail "trial" "the control run timed out and the tree could not be put back afterwards"
fi

printf '%s\n' "$control_out" >> "$LOG"
printf '%s\n' "$control_out"

# The summary goes into the log as well as onto the console: the log is the evidence committed beside the
# list, and the figure the ceilings are checked against is this one.
summary=$(printf '== %s: %s row(s), %s killed, %s survived, %s unchanged, %s without a verdict in %ss' \
    "$LIST" "$ROW_COUNT" "$killed" "$survived" "$unchanged" "$other" "$((SECONDS - RUN_START))")
printf '\n%s\n' "$summary"
printf '   build %ss, slowest row %ss: %s\n' \
    "$BUILD_SECONDS" "$slowest_seconds" "${slowest_row:-no row ran}"
printf '   log: %s\n' "$LOG"
printf '%s\n' "$summary" >> "$LOG"

if [ "$number" -ne "$ROW_COUNT" ]; then
    fail "trial" "$ROW_COUNT row(s) in $LIST but $number were run: a short log is not a complete run"
fi

if [ "$survived" -ne 0 ] || [ "$unchanged" -ne 0 ] || [ "$other" -ne 0 ]; then
    fail "trial" "$survived row(s) survived, $unchanged did not recompile their mutant and $other produced no verdict; see $LOG"
fi

if ! printf '%s' "$control_out" | grep -q '^Passed!'; then
    if printf '%s' "$control_out" | grep -q 'RESULT=TIMEOUT'; then
        fail "trial" "the control run for $CONTROL did not finish within ${TRIAL_TIMEOUT}s"
    fi

    fail "trial" "the unmutated $FILE does not pass $CONTROL"
fi

printf '\nevery row killed its mutant, and the unmutated file is green\n'
