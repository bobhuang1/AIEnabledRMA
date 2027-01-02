#!/usr/bin/env bash
#
# A fast local check to run before a push. It is not a gate: CI and scripts/verify-all.sh stay the
# authority. It runs the line-ending rules, shell syntax, git diff --check, a locked build in the
# SDK container, and the tests a diff can reach.
#
# Which tests a diff reaches:
#   - a changed test file selects the class named by the file;
#   - a changed source file selects the test classes whose declared name contains the file's name;
#   - a changed file in a mutation shard's globs, or its test class, selects that shard's filter
#     through scripts/mutation-touched.sh, so the gate's own mapping stays the only list.
#
# BrowserChatTests, PublishLayoutTests and HybridScaleTests are left to the full gate: they need a
# browser, a publish or a scale build and are the slow classes this script exists to skip. No
# database is started, so tests that need PostgreSQL skip.
#
# Usage:
#   scripts/pre-push.sh [base]        # base defaults to origin/main, main, or HEAD~1
#
# Requirements: docker, git, bash, sed, grep.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
TIMEOUT_SECONDS=${PRE_PUSH_TIMEOUT_SECONDS:-900}

hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

step() { printf '\n== %s\n' "$1"; }

BASE=${1:-}
if [ -z "$BASE" ]; then
    for candidate in origin/main main; do
        if git rev-parse --verify --quiet "$candidate^{commit}" >/dev/null 2>&1; then
            BASE=$candidate
            break
        fi
    done
fi
if [ -z "$BASE" ] && git rev-parse --verify --quiet HEAD~1 >/dev/null 2>&1; then
    BASE=HEAD~1
fi

WORK=$(mktemp -d)
cleanup() {
    if [ -d "$WORK/tree" ]; then
        if ! rm -rf "$WORK/tree" >/dev/null 2>&1 && command -v docker >/dev/null 2>&1; then
            docker run --rm -v "$(hostpath "$WORK/tree"):/tree" "$SDK_IMAGE" \
                bash -lc 'find /tree -mindepth 1 -delete' >/dev/null 2>&1 || true
            rm -rf "$WORK/tree" >/dev/null 2>&1 || true
        fi
    fi
    rm -rf "$WORK" >/dev/null 2>&1 || true
}
trap cleanup EXIT

step "line endings: tracked files follow the LF/CRLF rules"
./scripts/check-line-endings.sh

step "shell syntax: every script parses"
for script in scripts/*.sh; do
    bash -n "$script"
done
git diff --check

CHANGED="$WORK/changed.txt"
{
    if [ -n "$BASE" ]; then
        merge_base=$(git merge-base "$BASE" HEAD 2>/dev/null || printf '%s' "$BASE")
        git diff --name-only "$merge_base"...HEAD
    fi
    git diff --name-only
    git diff --cached --name-only
} | sed '/^$/d' | LC_ALL=C sort -u > "$CHANGED"

step "diff: $(wc -l < "$CHANGED" | tr -d ' ') changed path(s) against ${BASE:-the index}"

declare -a tokens=()
add_token() {
    local token=$1 clean

    [ -n "$token" ] || return 0
    clean=${token//[^A-Za-z0-9_]/}
    [ -n "$clean" ] || return 0

    local existing
    for existing in "${tokens[@]:-}"; do
        [ "$existing" = "$clean" ] && return 0
    done

    tokens+=("$clean")
}

while IFS= read -r path; do
    [ -n "$path" ] || continue

    case "$path" in
        tests/*/*.cs)
            name=${path##*/}
            add_token "${name%.cs}"
            ;;
        src/*/*.cs)
            name=${path##*/}
            stem=${name%.cs}
            [ -n "$stem" ] || continue

            while IFS= read -r declared; do
                [ -n "$declared" ] || continue
                add_token "${declared##*[[:space:]]}"
            done < <(grep -HoE -- \
                "(class|record|struct|interface)[[:space:]]+[A-Za-z0-9_]*${stem}[A-Za-z0-9_]*" \
                tests/AIEnabledRma.Tests/*.cs 2>/dev/null || true)
            ;;
    esac
done < "$CHANGED"

for config in mutation/stryker-*.json; do
    [ -f "$config" ] || continue

    project=${config##*/stryker-}
    project=${project%.json}

    if scripts/mutation-touched.sh "$project" < "$CHANGED" >/dev/null 2>&1; then
        filter=$(sed -n '/"test-case-filter"[[:space:]]*:/p' "$config" \
            | sed -e 's/^[^:]*:[[:space:]]*//' \
            | sed -n 's/^"\(.*\)".*$/\1/p' \
            | tr -d '\r')

        while IFS= read -r entry; do
            [ -n "$entry" ] || continue
            entry=${entry##*~}
            add_token "$entry"
        done < <(printf '%s\n' "$filter" | tr '|' '\n')
    fi
done

excluded="FullyQualifiedName!~HybridScaleTests&FullyQualifiedName!~BrowserChatTests&FullyQualifiedName!~PublishLayoutTests"
test_filter=""
if [ "${#tokens[@]}" -gt 0 ]; then
    joined=$(printf 'FullyQualifiedName~%s|' "${tokens[@]}")
    joined=${joined%|}
    test_filter="(${joined})&${excluded}"
    printf 'test filter: %s\n' "$test_filter"
    printf 'note  BrowserChatTests, PublishLayoutTests and HybridScaleTests are left to the full gate\n'
    printf 'note  no database is started; tests that need PostgreSQL skip\n'
else
    printf 'no changed path selects a test class; the build runs without tests\n'
fi

command -v docker >/dev/null 2>&1 || { printf 'pre-push: docker is required for the build\n' >&2; exit 2; }

step "build and affected tests in the SDK container"
mkdir -p "$WORK/tree"
tar -cf - --exclude=./.git --exclude=./data --exclude='*/bin' --exclude='*/obj' . \
    | tar -xf - -C "$WORK/tree"

mount=$(hostpath "$WORK/tree")
set +e
MSYS_NO_PATHCONV=1 timeout "$TIMEOUT_SECONDS" docker run --rm \
    -v rma-verify-all-nuget:/root/.nuget/packages \
    -v "$mount:/build" -w /build \
    -e DOTNET_NOLOGO=true -e DOTNET_CLI_TELEMETRY_OPTOUT=true \
    -e "PRE_PUSH_TEST_FILTER=$test_filter" \
    "$SDK_IMAGE" bash -lc '
        set -euo pipefail
        dotnet restore AIEnabledRma.slnx --locked-mode
        dotnet build AIEnabledRma.slnx --no-restore -warnaserror
        if [ -n "${PRE_PUSH_TEST_FILTER:-}" ]; then
            dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build \
                --filter "$PRE_PUSH_TEST_FILTER" --logger "console;verbosity=normal"
        fi
    '
status=$?
set -e
if [ "$status" -eq 124 ]; then
    printf '\npre-push: stopped after %s s; run ./scripts/verify-all.sh for the full gate\n' "$TIMEOUT_SECONDS" >&2
fi
if [ "$status" -ne 0 ]; then
    exit "$status"
fi

printf '\npre-push checks passed\n'
