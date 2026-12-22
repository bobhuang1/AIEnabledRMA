#!/usr/bin/env bash
#
# Check the second host before the registry pull and key-rotation rehearsal (owner check 6): the
# registry pull values, the trial preflight (values, hostnames, mailbox, alert receiver and DNS),
# and the production pack with the registry override resolved. It never starts a container, sends
# a request or prints a secret value.
#
# Usage:
#   scripts/second-host-preflight.sh prod.env
#   scripts/second-host-preflight.sh --env-file prod.env --alert-env /etc/aienabledrma/alert.env
#   scripts/second-host-preflight.sh prod.env --skip-dns --skip-compose   # offline self-test
#
# Options:
#   --env-file <file>   env file to check, default prod.env
#   --alert-env <file>  alert env file passed to scripts/trial-preflight.sh, default /etc/aienabledrma/alert.env
#   --skip-dns          skip the DNS checks (passed to scripts/trial-preflight.sh)
#   --skip-compose      skip the registry override compose resolve (offline self-test)
#
# Environment:
#   DOCKER              docker binary for the registry compose resolve, default docker
#
# Exit: 0 when all checks pass; 1 when a check fails; 2 for bad usage or a missing env file.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
. "$REPO_ROOT/scripts/validation-lib.sh"

ENV_FILE=prod.env
ALERT_ENV=/etc/aienabledrma/alert.env
SKIP_DNS=0
SKIP_COMPOSE=0
DOCKER=${DOCKER:-docker}

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file) [ "$#" -ge 2 ] || usage 2; ENV_FILE=$2; shift 2 ;;
        --alert-env) [ "$#" -ge 2 ] || usage 2; ALERT_ENV=$2; shift 2 ;;
        --skip-dns) SKIP_DNS=1; shift ;;
        --skip-compose) SKIP_COMPOSE=1; shift ;;
        -h|--help) usage 0 ;;
        -*) echo "second-host-preflight: unknown option $1" >&2; usage 2 ;;
        *) ENV_FILE=$1; shift ;;
    esac
done

[ -f "$ENV_FILE" ] || { echo "second-host-preflight: $ENV_FILE does not exist" >&2; exit 2; }

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

set +e
set -a
# shellcheck disable=SC1090
. "$ENV_FILE"
source_status=$?
set +a
set -e
if [ "$source_status" != 0 ]; then
    echo "second-host-preflight: could not read $ENV_FILE" >&2
    exit 2
fi

registry_is_valid() {
    local value=$1 host path part
    case "$value" in
        */*) ;;
        *) return 1 ;;
    esac
    host=${value%%/*}
    path=${value#*/}
    case "$host" in
        "."|"..") return 1 ;;
    esac
    [[ "$host" =~ ^[A-Za-z0-9._-]+(:[0-9]+)?$ ]] || return 1
    [[ "$path" =~ ^[a-z0-9._-]+(/[a-z0-9._-]+)*$ ]] || return 1
    local IFS=/
    for part in $path; do
        case "$part" in
            "."|"..") return 1 ;;
        esac
    done
    return 0
}

registry=${RMA_IMAGE_REGISTRY:-}
if [ -z "$registry" ] || has_placeholder "$registry" || [[ "$registry" == *"<"* || "$registry" == *">"* ]]; then
    fail "RMA_IMAGE_REGISTRY is set to the registry host and namespace" "set <registry-host>/<namespace> in $ENV_FILE"
elif [[ "$registry" == *://* ]]; then
    fail "RMA_IMAGE_REGISTRY is a host and namespace, not a URL" "got '$registry'"
elif ! registry_is_valid "$registry"; then
    fail "RMA_IMAGE_REGISTRY is a registry host and namespace" "got '$registry'; use <registry-host>/<namespace> with lowercase path parts and no empty, '.' or '..' part"
else
    pass "RMA_IMAGE_REGISTRY is set to $registry"
fi

tag=${RMA_IMAGE_TAG:-}
if [ -z "$tag" ] || has_placeholder "$tag" || [[ "$tag" == *"<"* || "$tag" == *">"* ]]; then
    fail "RMA_IMAGE_TAG is set to the release commit" "set RMA_IMAGE_TAG=<release-commit> in $ENV_FILE"
elif ! [[ "$tag" =~ ^[A-Za-z0-9._-]+$ ]]; then
    fail "RMA_IMAGE_TAG is a tag name" "got '$tag'"
else
    pass "RMA_IMAGE_TAG is set to $tag"
fi

if [ -f deploy/compose.registry.yml ]; then
    pass "deploy/compose.registry.yml exists"
else
    fail "deploy/compose.registry.yml exists" "the registry override file is missing"
fi

trial_args=(--env-file "$ENV_FILE" --alert-env "$ALERT_ENV" --skip-compose)
if [ "$SKIP_DNS" = 1 ]; then
    trial_args+=(--skip-dns)
fi
trial_output=$(bash scripts/trial-preflight.sh "${trial_args[@]}" 2>&1) && trial_status=0 || trial_status=$?
if [ "$trial_status" = 0 ]; then
    pass "trial preflight passed with $ENV_FILE"
else
    trial_detail=$(printf '%s\n' "$trial_output" | awk '
        /^FAIL  / { sub(/^FAIL  /, ""); detail = detail (detail == "" ? "" : "; ") $0 }
        END { print detail }')
    fail "trial preflight passed with $ENV_FILE" "${trial_detail:-$(printf '%s\n' "$trial_output" | tail -n 3 | tr '\n' ' ')}"
fi

if [ "$SKIP_COMPOSE" = 0 ]; then
    if ! command -v "$DOCKER" >/dev/null 2>&1; then
        fail "the registry override resolves with $ENV_FILE" "docker is required; pass --skip-compose for an offline check"
    elif override_output=$(MSYS_NO_PATHCONV=1 "$DOCKER" compose \
        -f docker-compose.prod.yml -f deploy/compose.registry.yml \
        --env-file "$ENV_FILE" config --quiet 2>&1); then
        pass "the registry override resolves with $ENV_FILE"
    else
        fail "the registry override resolves with $ENV_FILE" "$(printf '%s\n' "$override_output" | tail -n 3 | tr '\n' ' ')"
    fi
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d problem(s). The second host is not ready.\n' "$failures" >&2
    exit 1
fi

printf '\nThe second host is ready: pull values, trial preflight and the registry override passed.\n'
