#!/usr/bin/env bash
#
# The review sheet for knowledge-base/: which articles no longer match the hash a reviewer signed in
# REVIEWED.sha256, which have no line at all, and which line has no article. The loader refuses all three
# outside Development, so this is the same question asked before a deployment rather than at startup.
#
# Usage:
#   scripts/corpus-review.sh            # report; exit 1 if any article needs a re-read
#   scripts/corpus-review.sh --write    # rewrite REVIEWED.sha256 from the files on disk
#
# `--write` is the sign-off, not the review: it records what is on disk now. Read the articles the report
# marks first, then run it and commit the manifest in the same commit as the text you re-read.
#
# Environment:
#   CORPUS_ROOT  corpus directory, default knowledge-base beside this script's repository root. The
#                manifest is CORPUS_ROOT/REVIEWED.sha256.
#
# The format is the one KnowledgeBaseLoader.ReadReviewedHashes parses: a 64-character digest, then two
# spaces, then the path relative to the corpus root with forward slashes; blank lines and # comments are
# allowed.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
CORPUS_ROOT=${CORPUS_ROOT:-$REPO_ROOT/knowledge-base}
CORPUS_ROOT=${CORPUS_ROOT%/}
MANIFEST="$CORPUS_ROOT/REVIEWED.sha256"

MODE=report
while [ $# -gt 0 ]; do
    case "$1" in
        --write) MODE=write; shift ;;
        -h|--help) sed -n '2,22p' "$0"; exit 0 ;;
        *)
            printf 'FAIL  corpus-review\n        unknown option %s\n' "$1" >&2
            exit 1
            ;;
    esac
done

if [ ! -d "$CORPUS_ROOT" ]; then
    printf 'FAIL  corpus-review\n        %s is not a directory\n' "$CORPUS_ROOT" >&2
    exit 1
fi

if command -v sha256sum >/dev/null 2>&1; then
    HASH=(sha256sum)
elif command -v shasum >/dev/null 2>&1; then
    HASH=(shasum -a 256)
else
    printf 'FAIL  corpus-review\n        sha256sum or shasum is required to hash the articles\n' >&2
    exit 1
fi

hash_file() {
    "${HASH[@]}" "$1" | cut -d' ' -f1
}

declare -A recorded=()
recorded_lines=0
malformed=0

if [ -f "$MANIFEST" ]; then
    line_no=0
    while IFS= read -r line || [ -n "$line" ]; do
        line_no=$((line_no + 1))
        line=${line%$'\r'}
        line=${line#"${line%%[![:space:]]*}"}
        [ -z "$line" ] && continue
        case "$line" in \#*) continue ;; esac

        if [[ ! $line =~ ^([0-9A-Fa-f]{64})[[:space:]]+(.+)$ ]]; then
            printf 'MALFORMED  REVIEWED.sha256 line %d: %s\n' "$line_no" "$line"
            malformed=$((malformed + 1))
            continue
        fi

        recorded["${BASH_REMATCH[2]}"]=${BASH_REMATCH[1],,}
        recorded_lines=$((recorded_lines + 1))
    done < "$MANIFEST"
fi

declare -A current=()
ok=0
changed=0
new=0

if [ ! -f "$MANIFEST" ]; then
    printf 'NO MANIFEST  %s\n' "$MANIFEST"
fi

while IFS= read -r file; do
    relative=${file#"$CORPUS_ROOT"/}
    actual=$(hash_file "$file")
    current["$relative"]=$actual

    if [ -z "${recorded[$relative]+x}" ]; then
        printf 'NEW        %s\n' "$relative"
        new=$((new + 1))
    elif [ "${recorded[$relative]}" != "$actual" ]; then
        printf 'CHANGED    %s  (reviewed %s, now %s)\n' \
            "$relative" "${recorded[$relative]:0:12}" "${actual:0:12}"
        changed=$((changed + 1))
    else
        printf 'OK         %s\n' "$relative"
        ok=$((ok + 1))
    fi
done < <(find "$CORPUS_ROOT" -type f -name '*.md' ! -name 'README.md' -print | LC_ALL=C sort)

missing=0
stale=0
for relative in "${!recorded[@]}"; do
    if [ -z "${current[$relative]+x}" ]; then
        if [ -f "$CORPUS_ROOT/$relative" ]; then
            printf 'STALE      %s  (line for a file that is not an article)\n' "$relative"
            stale=$((stale + 1))
        else
            printf 'MISSING    %s  (line with no file)\n' "$relative"
            missing=$((missing + 1))
        fi
    fi
done

printf '\n== %d article(s): %d ok, %d changed, %d new, %d missing, %d stale, %d malformed manifest line(s)\n' \
    "${#current[@]}" "$ok" "$changed" "$new" "$missing" "$stale" "$malformed"

if [ "$MODE" = write ]; then
    if [ "${#current[@]}" -eq 0 ]; then
        printf 'FAIL  corpus-review\n        no articles in %s; refusing to write an empty manifest\n' "$CORPUS_ROOT" >&2
        exit 1
    fi

    for relative in "${!current[@]}"; do
        if [ -z "${recorded[$relative]+x}" ]; then
            printf 'ADDED      %s\n' "$relative"
        elif [ "${recorded[$relative]}" != "${current[$relative]}" ]; then
            printf 'REWRITTEN  %s\n' "$relative"
        fi
    done
    for relative in "${!recorded[@]}"; do
        [ -z "${current[$relative]+x}" ] && printf 'REMOVED    %s\n' "$relative"
    done

    tmp=$(mktemp "${MANIFEST}.XXXXXX")
    trap 'rm -f "$tmp"' EXIT
    printf '%s\n' "${!current[@]}" | LC_ALL=C sort | while IFS= read -r relative; do
        printf '%s  %s\n' "${current[$relative]}" "$relative"
    done > "$tmp"
    mv "$tmp" "$MANIFEST"
    trap - EXIT

    printf 'wrote %d line(s) to %s; review the diff and commit it with the articles you re-read\n' \
        "${#current[@]}" "$MANIFEST"
    exit 0
fi

if [ ! -f "$MANIFEST" ] || [ "$changed" -gt 0 ] || [ "$new" -gt 0 ] || [ "$missing" -gt 0 ] \
    || [ "$stale" -gt 0 ] || [ "$malformed" -gt 0 ]; then
    printf 're-read the marked articles, then run this script with --write and commit the manifest with them\n' >&2
    exit 1
fi

printf 'every article matches the hash a reviewer recorded\n'
