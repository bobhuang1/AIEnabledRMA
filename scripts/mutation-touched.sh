#!/usr/bin/env bash
#
# Which shards a pull request can reach. Reads changed paths on stdin and answers for one shard: does
# any of them match a glob that shard's Stryker config mutates, or live in a test file the filter it
# runs names?
#
# Why it exists: the nightly is the wrong moment to learn that a change created a survivor. A pull
# request that edits a mutated file should fail review, and the shards it cannot reach should not
# spend runner hours pretending to check it. The mapping is read from `mutation/stryker-<project>.json`
# rather than written down here, so the matrix in the workflow stays the only list of shards and a
# shard that starts mutating a new file is selectable the moment its config says so.
#
# The tests are half of that mapping. Deleting a test, or weakening one until it stops asserting, kills
# no mutant by itself: it makes the mutant survive, which is the regression a shard is gated on. A
# selection that read only `mutate` would run nothing for exactly the change that causes the survivor.
# So a path in a file whose test class the shard's `test-case-filter` runs selects the shard too, read
# from the same config. An entry there is a substring of a fully qualified test name, the way
# `dotnet test --filter FullyQualifiedName~X` reads it; the file-level form is that the file declares a
# type whose name contains the entry - not that the entry appears somewhere in the file's text, which
# would select the shard for a comment that mentions the class.
#
# The third case is the gate's own files, which no glob and no test names. `scripts/mutation.sh` is
# every shard's business and `mutation/baseline.json` is every shard's budget, so a change to either
# selects all of them. A `mutation/stryker-<project>.json` selects that one shard: it decides what that
# shard mutates, so it can change its population and its survivors without touching a line the shard
# runs on. Without these three, the one change nobody can gate - the gate - is the one a pull request
# could merge unchecked.
#
# Usage:
#   git diff --name-only "$BASE...HEAD" | scripts/mutation-touched.sh privacy
#
# Exit status:
#   0  a changed path matches one of the shard's globs, is a test file its filter runs, or is the gate
#      itself (the script or the budget, which select every shard, or this shard's own config); the line
#      printed names the path and what selected it
#   1  none matches; the line printed says so, on stderr, so a caller piping stdout still sees it
#   2  the shard has no config, the config names no globs, or no shard was named
#
# The globs are the ones Stryker resolves from the test project, so `**/` means any directory depth
# and the tail after it identifies the file. Only the leading `**/` is interpreted: every glob in this
# repository has that form, and a wildcard further in would need Stryker's own matcher rather than a
# second implementation of it here.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
CONFIG_DIR="$REPO_ROOT/mutation"

# The gate's own machinery, beside the selector rather than named in the workflow: the script every
# shard runs, and the budget every shard is compared with.
SELF_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
GATE_SCRIPT="$SELF_DIR/mutation.sh"
BASELINE="$CONFIG_DIR/baseline.json"

PROJECT=${1:-}

if [ -z "$PROJECT" ]; then
    printf 'usage: git diff --name-only <base>...HEAD | scripts/mutation-touched.sh <project>\n' >&2
    exit 2
fi

CONFIG="$CONFIG_DIR/stryker-$PROJECT.json"

if [ ! -f "$CONFIG" ]; then
    printf 'no config for %s: %s does not exist\n' "$PROJECT" "$CONFIG" >&2
    exit 2
fi

# The entries between `"mutate": [` and the closing bracket. Quoted strings outside that range - the
# project name, the test filter - would otherwise be read as globs, and a filter read as a glob matches
# nothing while looking like a selection. `1d` drops the `"mutate": [` line itself, which the second
# reader would otherwise take for an entry, and `tr` drops the carriage return a checkout with
# core.autocrlf leaves on every line: a glob ending in one matches no path and fails silently.
GLOBS=$(sed -n '/"mutate"[[:space:]]*:/,/^[[:space:]]*\]/p' "$CONFIG" \
    | sed -e '1d' \
    | sed -n 's/^[[:space:]]*"\([^"]*\)".*$/\1/p' \
    | tr -d '\r')

if [ -z "$GLOBS" ]; then
    printf '%s names no mutate globs: its report would be about the project rather than a file\n' "$PROJECT" >&2
    exit 2
fi

# The test files the shard's filter runs, each with the entry that selected it so the log says why.
# Entries are split on `|`, the way the filter itself is, and taken from the config rather than listed
# here: a shard that starts running another test class is selectable the moment its filter names it.
FILTER=$(sed -n '/"test-case-filter"[[:space:]]*:/p' "$CONFIG" \
    | sed -e 's/^[^:]*:[[:space:]]*//' \
    | sed -n 's/^"\(.*\)".*$/\1/p' \
    | tr -d '\r')

TEST_FILES=''
TEST_FILES_BUILT=0

# Build the test-file map. It is called only when a changed path matched neither a glob nor the gate,
# so most calls never read the test tree. One call reads each candidate file once: one glob over
# `tests/*/*.cs` (no `find` fork, no descent into `bin` or `obj`) and one `grep` pass that names
# every filter entry at once. A shard's config holds up to twelve entries, and one pass per entry
# over a bind-mounted checkout is what made the selector tests take about fifty minutes.
build_test_files() {
    [ "$TEST_FILES_BUILT" = 1 ] && return 0
    TEST_FILES_BUILT=1

    [ -n "$FILTER" ] || return 0

    local tokens=() token entry candidate name line declared alternation
    local -A matched=()

    while IFS= read -r entry; do
        [ -n "$entry" ] || continue

        case "$entry" in
            *'~'*) token=${entry##*~} ;;
            *) token=$entry ;;
        esac

        [ -n "$token" ] && tokens+=("$token")
    done < <(printf '%s
' "$FILTER" | tr '|' '
')

    [ "${#tokens[@]}" -gt 0 ] || return 0

    # `tests/*/*.cs` in bash rather than `find`: no fork, and the pattern never descends into `bin`
    # or `obj`. nullglob keeps a tree with no test files from turning the pattern into a path that
    # does not exist.
    local sources=()
    shopt -s nullglob
    sources=("$REPO_ROOT"/tests/*/*.cs)
    shopt -u nullglob

    [ "${#sources[@]}" -gt 0 ] || return 0

    # A file named after a test class. Tokens are read in filter order, so the token printed is the
    # first entry that names the file. Folded, because the filter matches a name case-insensitively:
    # a token compared as written would silently select nothing wherever the two disagree on case.
    for token in "${tokens[@]}"; do
        for candidate in "${sources[@]}"; do
            [ -n "${matched[$candidate]+x}" ] && continue

            # Expanded rather than cut with `basename`: this runs once per test file and once per
            # filter entry, and on this machine's bash a fork per file costs seconds per shard.
            name=${candidate##*/}
            name=${name%.cs}

            if [[ "${name,,}" == *"${token,,}"* ]]; then
                matched[$candidate]=$token
            fi
        done
    done

    # Then the files that hold the class rather than being named after it: `McpPolicyToolTests` is
    # declared in `McpToolTests.cs`, and a rule that read only the file name would run nothing for a
    # change to the class the filter names.
    #
    # What counts is a declaration - `class`, `record`, `struct` or `interface`, then a name
    # containing the entry - and not the entry anywhere in the file's text. Text was the first form,
    # and it selects a shard for a comment: privacy's filter is `PiiRedactor|Redact`, and six files
    # that only mention the type - the mutation gate's own tests among them, which name it twice in
    # prose - were read as files its filter runs, so a change to any of them scheduled 192 mutants
    # for code it cannot move. A declaration is what `dotnet test --filter FullyQualifiedName~X`
    # actually runs.
    #
    # One grep over the list already resolved, never a walk of the tree: `bin` and `obj` on a
    # bind-mounted checkout cost tens of seconds per invocation, which is how the first form of this
    # rule went in and had to come out again. One pass covers every filter entry at once; an entry is
    # a class name or its prefix, which is how every committed filter is written, and
    # `MutationGateTests` fails when an entry stops resolving to a declaring file.
    printf -v alternation '%s|' "${tokens[@]}"
    alternation=${alternation%|}

    while IFS= read -r line; do
        [ -n "$line" ] || continue

        candidate=${line%%:*}
        declared=${line#*:}
        declared=${declared##*[[:space:]]}

        [ -n "${matched[$candidate]+x}" ] && continue

        for token in "${tokens[@]}"; do
            if [[ "${declared,,}" == *"${token,,}"* ]]; then
                matched[$candidate]=$token
                break
            fi
        done
    done < <(grep -HiEo -- "(class|record|struct|interface)[[:space:]]+[A-Za-z0-9_]*(${alternation})" "${sources[@]}" 2>/dev/null || true)

    for candidate in "${sources[@]}"; do
        [ -n "${matched[$candidate]+x}" ] || continue

        TEST_FILES+="${candidate#"$REPO_ROOT"/}|${matched[$candidate]}"$'
'
    done
}

# An expanded word is one pattern, not a list of them: `case $path in $pattern)` with `a|b` in the
# variable matches a literal `a|b` and nothing else. The two alternatives are written separately here,
# with `|` in the source rather than in the expansion, which is the form bash parses as a choice.
matches_any() {
    local path=$1 glob tail

    while IFS= read -r glob; do
        case "$glob" in
            '**/'*)
                tail=${glob#\*\*/}

                # shellcheck disable=SC2254 # unquoted on purpose: the expansion is the pattern.
                case "$path" in
                    $tail|*/$tail)
                        printf '%s: %s matches %s\n' "$PROJECT" "$path" "$glob"
                        return 0
                        ;;
                esac
                ;;
            *)
                case "$path" in
                    $glob)
                        printf '%s: %s matches %s\n' "$PROJECT" "$path" "$glob"
                        return 0
                        ;;
                esac
                ;;
        esac
    done <<< "$GLOBS"

    return 1
}

matches_gate() {
    local path=$1

    # This shard's own config, and only its own: a glob edit changes that shard's population, and seven
    # other shards running for it would be the nightly in review's time.
    if [ "$REPO_ROOT/$path" = "$CONFIG" ]; then
        printf '%s: %s is its own config\n' "$PROJECT" "$path"
        return 0
    fi

    if [ "$REPO_ROOT/$path" = "$GATE_SCRIPT" ] || [ "$REPO_ROOT/$path" = "$BASELINE" ]; then
        printf '%s: %s is the gate itself, so every shard runs\n' "$PROJECT" "$path"
        return 0
    fi

    return 1
}

matches_test_file() {
    local path=$1 candidate token

    build_test_files

    while IFS='|' read -r candidate token; do
        [ -n "$candidate" ] || continue

        if [ "$candidate" = "$path" ]; then
            printf '%s: %s is a test class its filter runs (%s)\n' "$PROJECT" "$path" "$token"
            return 0
        fi
    done <<< "$TEST_FILES"

    return 1
}

while IFS= read -r path; do
    [ -n "$path" ] || continue

    if matches_gate "$path" || matches_any "$path" || matches_test_file "$path"; then
        exit 0
    fi
done

printf '%s: no changed file matches %s, or the test classes its filter runs, or the gate itself\n' \
    "$PROJECT" "$(printf '%s' "$GLOBS" | tr '\n' ' ')" >&2
exit 1
