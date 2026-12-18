#!/usr/bin/env bash
# The deploy path: name the commit, then run the pack.
#
#   scripts/prod-up.sh                          # build, migrate, then up -d with the checkout's commit
#   scripts/prod-up.sh ps                       # any compose subcommand, same environment
#   PROD_ENV_FILE=staging.env scripts/prod-up.sh
#
# Why this exists: every image the pack builds carries the commit it was built from, in its label and
# in the RAG host's first log line, and compose cannot run git - the value has to be passed in. A bare
# `docker compose -f docker-compose.prod.yml up -d --build` therefore writes `unknown` into all three
# images and nothing fails: the deployment is up, and "which commit is this" has no answer. The prefix
# that prevents it is easy to forget, so the documented command is this script rather than a line an
# operator has to remember to type with the right enumeration.
#
# GIT_REVISION, if it is already exported, is used unchanged (CI passes one). Otherwise it comes from
# the checkout, and a checkout git cannot answer for is refused rather than labelled `unknown`: that
# label is the silent case this script exists to end. A dirty tree is a warning, not a refusal - the
# images name the commit, and an operator deploying uncommitted work should be told so.
set -euo pipefail
cd "$(dirname "$0")/.."

if [ -z "${GIT_REVISION:-}" ]; then
    if ! GIT_REVISION=$(git rev-parse --verify HEAD 2>/dev/null); then
        echo "prod-up: git cannot name this checkout's commit, so the images would say 'unknown'." >&2
        echo "         Export GIT_REVISION=<sha> to deploy a particular build." >&2
        exit 2
    fi
fi

if [ -n "$(git status --porcelain --untracked-files=no 2>/dev/null || true)" ]; then
    echo "prod-up: warning: the tree has uncommitted changes, and the images will name $GIT_REVISION," >&2
    echo "         which is not all of what they carry." >&2
fi

env_file=${PROD_ENV_FILE:-prod.env}
if [ ! -f "$env_file" ]; then
    echo "prod-up: no $env_file. Copy deploy/prod.env.example to $env_file and fill it in, or set" >&2
    echo "         PROD_ENV_FILE to the file that holds the pack's required values." >&2
    exit 2
fi

# The deploy path builds the images, applies pending migrations with the one-shot migrate service,
# and only then starts the pack on those images. A migration that fails stops here, before the old
# containers are replaced. Any explicit compose subcommand is passed through unchanged.
if [ "$#" -eq 0 ]; then
    GIT_REVISION="$GIT_REVISION" docker compose -f docker-compose.prod.yml --env-file "$env_file" --profile ops build
    GIT_REVISION="$GIT_REVISION" docker compose -f docker-compose.prod.yml --env-file "$env_file" --profile ops run --rm migrate
    set -- up -d --no-build
fi

GIT_REVISION="$GIT_REVISION" exec docker compose -f docker-compose.prod.yml --env-file "$env_file" "$@"
