#!/usr/bin/env bash
#
# Mark every knowledge-base article as reviewed by one named person and sign the manifest.
#
# The corpus starts with the synthetic reviewer name `docs-team`. Production needs a real named
# reviewer. This helper reads the article ids from the front matter, refuses a synthetic or
# placeholder name, and either prints the per-article commands (the default) or runs them through
# DbAdmin and rewrites the reviewed-hash manifest.
#
# By default DbAdmin runs in the pack's one-shot `migrate` service through Docker Compose, with the
# corpus directory mounted at /corpus. That works on an owner host with Docker Compose and no .NET
# SDK. Set DBADMIN_CMD to use a local DbAdmin build instead.
#
# On Git Bash (MINGW/MSYS/CYGWIN) the script converts the corpus and env-file paths for Docker and
# sets MSYS_NO_PATHCONV=1 for the compose call. The compose run uses --no-deps: kb-mark-reviewed
# reads and writes files only, so it needs no database.
#
# Usage:
#   scripts/corpus-sign.sh --by "Real Reviewer Name"
#   scripts/corpus-sign.sh --by "Real Reviewer Name" --apply
#   scripts/corpus-sign.sh --by "Real Reviewer Name" --date 2026-12-19 --next-review 2027-12-19 --apply
#
# Flags:
#   --by "<name>"          required. The reviewer's full name; not `docs-team`.
#   --path <dir>           corpus directory, default knowledge-base.
#   --env-file <file>      env file for the compose DbAdmin service, default $PROD_ENV_FILE or prod.env.
#   --date YYYY-MM-DD      reviewed date passed to kb-mark-reviewed (default the tool's today).
#   --next-review YYYY-MM-DD  next review date passed to kb-mark-reviewed.
#   --apply                run the commands and rewrite REVIEWED.sha256 with scripts/corpus-review.sh --write.
#                          Without it, print the commands and change nothing.
#   -h, --help             show this usage.
#
# Environment:
#   DBADMIN_CMD            command prefix for a local DbAdmin, for example
#                          `dotnet run --project tools/DbAdmin --`. When unset, DbAdmin runs in the
#                          compose `migrate` service.
#   DOCKER                 docker binary, default docker.
#   COMPOSE_FILE           compose file, default docker-compose.prod.yml.
#   PROD_ENV_FILE          env file, default prod.env; --env-file overrides it.
#
# Run `scripts/corpus-review.sh` first, read every CHANGED or NEW article, then use this helper.
# Applying it signs every article in the corpus under the named reviewer's name.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-0}"
}

reviewer=""
corpus_path="knowledge-base"
env_file=${PROD_ENV_FILE:-prod.env}
apply=0
date_value=""
next_review_value=""

while [ "$#" -gt 0 ]; do
    case "$1" in
        --by)
            [ "$#" -ge 2 ] || { echo "corpus-sign: --by needs a reviewer name." >&2; usage 2; }
            reviewer=$2
            shift 2
            ;;
        --path)
            [ "$#" -ge 2 ] || { echo "corpus-sign: --path needs a directory." >&2; usage 2; }
            corpus_path=$2
            shift 2
            ;;
        --env-file)
            [ "$#" -ge 2 ] || { echo "corpus-sign: --env-file needs a file." >&2; usage 2; }
            env_file=$2
            shift 2
            ;;
        --date)
            [ "$#" -ge 2 ] || { echo "corpus-sign: --date needs YYYY-MM-DD." >&2; usage 2; }
            date_value=$2
            shift 2
            ;;
        --next-review)
            [ "$#" -ge 2 ] || { echo "corpus-sign: --next-review needs YYYY-MM-DD." >&2; usage 2; }
            next_review_value=$2
            shift 2
            ;;
        --apply) apply=1; shift ;;
        -h|--help) usage 0 ;;
        *) echo "corpus-sign: unknown option $1" >&2; usage 2 ;;
    esac
done

if [ -z "${reviewer//[[:space:]]/}" ]; then
    echo "corpus-sign: --by \"<reviewer full name>\" is required." >&2
    exit 2
fi

lower_name=$(printf '%s' "$reviewer" | tr '[:upper:]' '[:lower:]')
case "$lower_name" in
    docs-team|*replace-me*|*replace-with-*|*replace_me*|*placeholder*|*example*)
        echo "corpus-sign: '$reviewer' is not a real reviewer name." >&2
        exit 2
        ;;
esac

for label_value in "date:$date_value" "next-review:$next_review_value"; do
    label=${label_value%%:*}
    value=${label_value#*:}

    if [ -n "$value" ] && ! [[ "$value" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]]; then
        echo "corpus-sign: --$label needs YYYY-MM-DD, got '$value'." >&2
        exit 2
    fi
done

if [ ! -d "$corpus_path" ]; then
    echo "corpus-sign: corpus directory not found: $corpus_path" >&2
    exit 2
fi

corpus_dir=$(cd "$corpus_path" && pwd)

mapfile -t articles < <(
    find "$corpus_dir" -type f -name '*.md' ! -name 'README.md' -print | LC_ALL=C sort
)

if [ "${#articles[@]}" -eq 0 ]; then
    echo "corpus-sign: no articles found under $corpus_dir." >&2
    exit 2
fi

ids=()
for file in "${articles[@]}"; do
    id=$(awk '
        NR == 1 {
            sub(/\r$/, "")
            if ($0 != "---") exit
            next
        }
        {
            sub(/\r$/, "")
            if ($0 == "---") exit
            if ($0 ~ /^id:[[:space:]]*/) {
                sub(/^id:[[:space:]]*/, "")
                sub(/[[:space:]]+$/, "")
                print
                exit
            }
        }
    ' "$file")

    if [ -z "$id" ]; then
        echo "corpus-sign: article has no front-matter id: $file" >&2
        exit 2
    fi

    ids+=("$id")
done

docker_bin=${DOCKER:-docker}
compose_file=${COMPOSE_FILE:-docker-compose.prod.yml}
using_docker=0
windows_shell=0

case "$(uname -s 2>/dev/null || true)" in
    MINGW*|MSYS*|CYGWIN*) windows_shell=1 ;;
esac

docker_path() {
    if [ "$windows_shell" = 1 ] && command -v cygpath >/dev/null 2>&1; then
        cygpath -m "$1"
    else
        printf '%s' "$1"
    fi
}

if [ -n "${DBADMIN_CMD:-}" ]; then
    read -r -a dbadmin_parts <<<"$DBADMIN_CMD"
    if [ "${#dbadmin_parts[@]}" -eq 0 ]; then
        echo "corpus-sign: DBADMIN_CMD is empty." >&2
        exit 2
    fi
    dbadmin_path=$corpus_dir
else
    using_docker=1
    corpus_bind=$(docker_path "$corpus_dir")
    env_file_arg=$env_file
    if [ -f "$env_file" ]; then
        env_file_arg=$(docker_path "$env_file")
    fi

    dbadmin_parts=("$docker_bin" compose -f "$compose_file" --env-file "$env_file_arg" --profile ops run --rm -T --no-deps)
    if command -v id >/dev/null 2>&1; then
        dbadmin_parts+=(--user "$(id -u):$(id -g)")
    fi
    dbadmin_parts+=(-v "$corpus_bind:/corpus" migrate)
    dbadmin_path=/corpus
fi

run_dbadmin() {
    if [ "$using_docker" = 1 ] && [ "$windows_shell" = 1 ]; then
        MSYS_NO_PATHCONV=1 "${dbadmin_parts[@]}" "$@"
    else
        "${dbadmin_parts[@]}" "$@"
    fi
}

echo "Reviewer: $reviewer"
echo "Corpus:   $corpus_dir"
echo "Articles: ${#ids[@]}"

if [ "$apply" = 0 ]; then
    echo "Dry run: nothing is changed. Commands:"
    for id in "${ids[@]}"; do
        args=("${dbadmin_parts[@]}" kb-mark-reviewed --id "$id" --by "$reviewer" --apply)
        if [ -n "$date_value" ]; then
            args+=(--date "$date_value")
        fi
        if [ -n "$next_review_value" ]; then
            args+=(--next-review "$next_review_value")
        fi
        args+=(--path "$dbadmin_path")
        printf '  '
        for index in "${!args[@]}"; do
            [ "$index" -eq 0 ] || printf ' '
            printf '%q' "${args[$index]}"
        done
        printf '\n'
    done
    printf '  CORPUS_ROOT=%q bash scripts/corpus-review.sh --write\n' "$corpus_dir"
    echo "Re-run with --apply after reading every CHANGED or NEW article."
    exit 0
fi

if [ "$using_docker" = 1 ]; then
    if [ ! -f "$env_file" ]; then
        echo "corpus-sign: env file not found: $env_file. Copy deploy/prod.env.example to prod.env or pass --env-file." >&2
        exit 2
    fi
    if ! command -v "$docker_bin" >/dev/null 2>&1; then
        echo "corpus-sign: $docker_bin is required to run DbAdmin through Docker Compose. Set DBADMIN_CMD to run it another way." >&2
        exit 2
    fi
fi

for id in "${ids[@]}"; do
    echo "Marking reviewed: $id"
    args=(kb-mark-reviewed --id "$id" --by "$reviewer" --apply)
    if [ -n "$date_value" ]; then
        args+=(--date "$date_value")
    fi
    if [ -n "$next_review_value" ]; then
        args+=(--next-review "$next_review_value")
    fi
    args+=(--path "$dbadmin_path")
    run_dbadmin "${args[@]}"
done

CORPUS_ROOT="$corpus_dir" bash scripts/corpus-review.sh --write

echo "Signed ${#ids[@]} article(s) under '$reviewer' and rewrote the reviewed-hash manifest."
echo "Review the diff and commit the manifest with the articles."
