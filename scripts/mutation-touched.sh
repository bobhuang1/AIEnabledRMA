#!/usr/bin/env bash
#
# Which shards a pull request can reach. Reads changed paths on stdin and answers for one shard: does
# any of them match a glob that shard's Stryker config mutates?
#
# Why it exists: the nightly is the wrong moment to learn that a change created a survivor. A pull
# request that edits a mutated file should fail review, and the shards it cannot reach should not
# spend runner hours pretending to check it. The mapping is read from `mutation/stryker-<project>.json`
# rather than written down here, so the matrix in the workflow stays the only list of shards and a
# shard that starts mutating a new file is selectable the moment its config says so.
#
# Usage:
#   git diff --name-only "$BASE...HEAD" | scripts/mutation-touched.sh privacy
#
# Exit status:
#   0  a changed path matches one of the shard's globs; the line printed names the path and the glob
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

while IFS= read -r path; do
    [ -n "$path" ] || continue

    if matches_any "$path"; then
        exit 0
    fi
done

printf '%s: no changed file matches %s\n' "$PROJECT" "$(printf '%s' "$GLOBS" | tr '\n' ' ')" >&2
exit 1
