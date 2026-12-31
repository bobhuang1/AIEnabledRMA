#!/usr/bin/env bash
# The deploy path: name the commit, back up, migrate, then start the pack and wait for health.
#
#   scripts/prod-up.sh                          # build, back up, migrate, then up -d --wait
#   scripts/prod-up.sh ps                       # any compose subcommand, same environment
#   PROD_ENV_FILE=staging.env scripts/prod-up.sh
#   SKIP_PRE_MIGRATION_BACKUP=1 scripts/prod-up.sh
#
# Why this exists: every image the pack builds carries the commit it was built from, in its label and
# in the RAG host's first log line, and compose cannot run git - the value has to be passed in. A bare
# `docker compose -f docker-compose.prod.yml up -d --build` therefore writes `unknown` into all three
# images and nothing fails: the deployment is up, and "which commit is this" has no answer. The prefix
# that prevents it is easy to forget, so the documented command is this script rather than a line an
# operator has to remember to type with the right enumeration.
#
# The default path backs up before it migrates, applies migrations with the one-shot migrate service,
# and then starts the pack with `--wait` so a new container that fails its health check fails the
# deploy. When that fails, the previous release is put back through scripts/prod-rollback.sh.
# Migrations are forward-only and must stay compatible with the previous release for one deploy:
# additive columns and tables only, no destructive rename or drop in the same release that ships code
# depending on it. The backup is the recovery point for anything that breaks that rule; set
# SKIP_PRE_MIGRATION_BACKUP=1 only when a backup cannot be taken and that risk is accepted.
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

rollback_on_failure=0

# The deploy path builds the images, takes a pre-migration backup, applies pending migrations with the
# one-shot migrate service, and only then starts the pack on those images. A migration that fails
# stops here, before the old containers are replaced. Any explicit compose subcommand is passed
# through unchanged.
if [ "$#" -eq 0 ]; then
    GIT_REVISION="$GIT_REVISION" docker compose -f docker-compose.prod.yml --env-file "$env_file" --profile ops build

    if [ "${SKIP_PRE_MIGRATION_BACKUP:-0}" != "1" ]; then
        echo "prod-up: taking a pre-migration backup with scripts/backup.sh." >&2
        ENV_FILE="$env_file" ./scripts/backup.sh backup
    fi

    GIT_REVISION="$GIT_REVISION" docker compose -f docker-compose.prod.yml --env-file "$env_file" --profile ops run --rm migrate
    set -- up -d --no-build --wait
    rollback_on_failure=1
fi

if ! GIT_REVISION="$GIT_REVISION" docker compose -f docker-compose.prod.yml --env-file "$env_file" "$@"; then
    if [ "$rollback_on_failure" = 1 ]; then
        echo "prod-up: the new containers did not become healthy; rolling back with scripts/prod-rollback.sh." >&2
        PROD_ENV_FILE="$env_file" ./scripts/prod-rollback.sh || echo "prod-up: rollback did not complete; inspect the release record and act by hand." >&2
    fi
    exit 1
fi
