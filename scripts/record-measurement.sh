#!/usr/bin/env bash
#
# Records a golden-set measurement by running the eval that measures it.
#
# The entry is written by the run itself, from the same score the acceptance test compares against, so
# nobody assembles JSON from a test log. The run appends the entry to eval/<set>-golden.json and does not
# compare it with the latest entry, because that comparison is exactly what a changed measurement fails;
# the diff is what a reviewer reads.
#
# A recording run therefore stops on purpose: the eval throws RecordingRunStoppedException once the entry
# is written, so a green run of that test always means the comparison ran. This script expects a non-zero
# exit for that reason, and checks that the entry was written and that the failure was that stop rather
# than a broken run.
#
# Usage:
#   scripts/record-measurement.sh retrieval
#   scripts/record-measurement.sh triage --notes "why the number moved"
#   scripts/record-measurement.sh retrieval --dry-run
#
# A triage run against a hosted model is opt-in. Read the key without echo first, so it is not in
# the command line or the shell history:
#   read -rsp 'RMA_EVAL_AI_API_KEY: ' RMA_EVAL_AI_API_KEY && export RMA_EVAL_AI_API_KEY
#   scripts/record-measurement.sh triage \
#     --provider openai-compatible --base-url https://api.example.com/v1 --model gpt-4o-mini \
#     --index "openai-compatible:gpt-4o-mini" --notes "first hosted-provider run"
#
# Options:
#   --notes TEXT       the entry's notes: what moved, and why
#   --index TEXT       what did the retrieving, when it is not what the latest entry names
#   --date YYYY-MM-DD  the day to record; default today in UTC
#   --provider NAME    Ai:Provider for the run (example-local or openai-compatible)
#   --base-url URL     endpoint for a hosted provider (required with openai-compatible)
#   --model NAME       model name for a hosted provider
#   --dry-run          print the entry and do not append it
#
# The API key is read from RMA_EVAL_AI_API_KEY and passed into the container by name, never printed.
#
# Environment:
#   SDK_IMAGE  the container the suite runs in (default mcr.microsoft.com/dotnet/sdk:10.0), so a
#              recorded run uses the same SDK the gate uses.
#
# The entry records the corpus fingerprint with the version of the algorithm that produced it. An
# entry whose version differs from the file's is refused by the appender rather than written: two
# hashes taken by different algorithms describe different inputs, so comparing them would report a
# corpus change that never happened.
#
# Requirements: docker.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}

usage() {
    printf 'usage: %s retrieval|triage [--notes TEXT] [--index TEXT] [--date YYYY-MM-DD] [--dry-run]\n' "$0" >&2
    exit 2
}

[ "$#" -ge 1 ] || usage

set_name=$1
shift

case $set_name in
    retrieval)
        filter='FullyQualifiedName~RetrievalGoldenSetTests.The_registered_retriever_meets_the_recorded_recall_at_three'
        ;;
    triage)
        filter='FullyQualifiedName~TriageGoldenSetTests.The_registered_pipeline_meets_the_recorded_triage_baseline'
        ;;
    *)
        usage
        ;;
esac

append=1
env_args=()
provider_value=""
base_url=""
model=""

while [ "$#" -gt 0 ]; do
    case $1 in
        --notes)
            [ "$#" -ge 2 ] || usage
            env_args+=(-e "GOLDEN_MEASUREMENT_NOTES=$2")
            shift 2
            ;;
        --index)
            [ "$#" -ge 2 ] || usage
            env_args+=(-e "GOLDEN_MEASUREMENT_INDEX=$2")
            shift 2
            ;;
        --date)
            [ "$#" -ge 2 ] || usage
            env_args+=(-e "GOLDEN_MEASUREMENT_DATE=$2")
            shift 2
            ;;
        --provider)
            [ "$#" -ge 2 ] || usage
            provider_value=$2
            shift 2
            ;;
        --base-url)
            [ "$#" -ge 2 ] || usage
            base_url=$2
            shift 2
            ;;
        --model)
            [ "$#" -ge 2 ] || usage
            model=$2
            shift 2
            ;;
        --dry-run)
            append=0
            shift
            ;;
        *)
            usage
            ;;
    esac
done

if [ "$append" = 1 ]; then
    env_args+=(-e GOLDEN_MEASUREMENT_APPEND=1)
fi

# A hosted-provider run is opt-in and needs its endpoint. The key is forwarded by name only.
if [ -n "$provider_value" ] || [ -n "$base_url" ] || [ -n "$model" ]; then
    [ -n "$provider_value" ] || { echo 'a provider flag was given without --provider' >&2; usage; }
    case "$provider_value" in
        example-local) ;;
        openai-compatible)
            [ -n "$base_url" ] || { echo '--provider openai-compatible needs --base-url' >&2; usage; }
            ;;
        *) echo "unknown provider '$provider_value': use example-local or openai-compatible" >&2; usage ;;
    esac

    env_args+=(-e "RMA_EVAL_AI_PROVIDER=$provider_value")
    [ -z "$base_url" ] || env_args+=(-e "RMA_EVAL_AI_BASE_URL=$base_url")
    [ -z "$model" ] || env_args+=(-e "RMA_EVAL_AI_MODEL=$model")

    # Pass the variable by name only: docker reads its value from this process's inherited
    # environment, so the key does not appear in argv. Export it or read it without echo first;
    # a value typed in the command stays in the shell history.
    if [ "$provider_value" = openai-compatible ] && [ -n "${RMA_EVAL_AI_API_KEY:-}" ]; then
        env_args+=(-e RMA_EVAL_AI_API_KEY)
    fi
fi

mount=$REPO_ROOT
if command -v cygpath >/dev/null 2>&1; then
    mount=$(cygpath -w "$REPO_ROOT")
fi

entry=artifacts/golden-$set_name-measurement.json
mkdir -p artifacts
rm -f "$entry"

printf '== recording a %s measurement\n' "$set_name"

# The tree is mounted writable because the run appends to the golden file in it: the entry belongs in
# the same review as the change that produced it.
#
# The exit status is expected to be non-zero: the eval stops on RecordingRunStoppedException after it
# writes the entry, so that a green run of the test always means the comparison ran. What is checked here
# instead is that the run failed for that reason, and left the entry behind.
set +e
log=$(MSYS2_ARG_CONV_EXCL='*' docker run --rm \
    -v "$mount:/build" \
    -v rma-verify-all-nuget:/root/.nuget/packages \
    -w /build \
    -e GOLDEN_MEASUREMENT_RECORD=1 \
    -e GOLDEN_MEASUREMENT_OUT=/build/$entry \
    "${env_args[@]}" \
    "$SDK_IMAGE" bash -lc "dotnet test tests/AIEnabledRma.Tests --filter \"$filter\" --nologo" 2>&1)
status=$?
set -e

printf '%s\n' "$log"

if [ "$status" -eq 0 ]; then
    printf 'the recording run reported success, so it did not stop at the guard: a recording run must not pass.\n' >&2
    exit 1
fi

if ! printf '%s\n' "$log" | grep -qF 'did not compare it with the latest entry'; then
    printf 'the run failed for a reason other than the recording guard: read the output above.\n' >&2
    exit 1
fi

echo
if [ -f "$entry" ]; then
    printf '== the entry this run measured\n'
    cat "$entry"
    rm -f "$entry"
else
    printf 'no entry was written: the run did not reach the recording step.\n' >&2
    exit 1
fi

echo
if [ "$append" = 1 ]; then
    if git rev-parse --git-dir >/dev/null 2>&1; then
        git --no-pager diff -- "eval/$set_name-golden.json"
    fi
    printf '\nthe entry is appended and uncommitted: read the diff, then say why the number moved in --notes.\n'
else
    printf 'dry run: the entry above was printed and not written.\n'
fi
