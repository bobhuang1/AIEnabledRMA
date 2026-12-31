#!/usr/bin/env bash
#
# Daily read-only check that no audit table holds rows past its retention window.
#
# `prune` is operator-run on purpose: a running site should never be a way to delete production
# data. That leaves the other failure unguarded: nobody runs it, and rows stay past the window the
# README promises. This check runs `prune --check` through the pack's own one-shot service, which
# counts rows past their window, records no sweep run and deletes nothing, and exits 3 when the
# total is not zero so the systemd timer's OnFailure alert reaches a person. Any other non-zero
# exit (1 for a usage or database error, 2 for a compose failure) means the check itself could not
# run and is reported as such, never as "run prune --apply".
#
# Usage:
#   scripts/retention-window-check.sh
#
# Environment:
#   PROD_ENV_FILE       env file passed to compose, default prod.env
#   RMA_COMPOSE_FILE    compose file, default docker-compose.prod.yml
#
# Requirements: docker with the compose plugin. Run from the checkout that holds prod.env.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

COMPOSE_FILE=${RMA_COMPOSE_FILE:-docker-compose.prod.yml}
ENV_FILE=${PROD_ENV_FILE:-prod.env}

if [ ! -f "$ENV_FILE" ]; then
    echo "retention-window-check: $ENV_FILE does not exist; run it from the checkout that holds prod.env." >&2
    exit 2
fi

status=0
output=$(MSYS_NO_PATHCONV=1 docker compose -f "$COMPOSE_FILE" --env-file "$ENV_FILE" --profile ops \
    run --rm migrate prune --check 2>&1) || status=$?

printf '%s\n' "$output"

case "$status" in
    0)
        echo "retention-window-check: no audit table holds rows past its retention window."
        ;;
    3)
        echo "retention-window-check: rows are past their retention window; review the report and run prune --apply." >&2
        ;;
    *)
        echo "retention-window-check: the check could not run (exit $status)." >&2
        ;;
esac

exit "$status"
