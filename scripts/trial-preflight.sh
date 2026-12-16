#!/usr/bin/env bash
#
# Check a trial deployment's env file before the first start. The hosts refuse example values at
# startup, but that refusal happens after the images are built and the database starts. This
# reports every missing or placeholder value, a bad hostname or mailbox, the alert receiver and
# (when asked) DNS and the compose resolve first.
#
# Usage:
#   scripts/trial-preflight.sh prod.env
#   scripts/trial-preflight.sh --env-file prod.env --alert-env /etc/aienabledrma/alert.env
#   scripts/trial-preflight.sh prod.env --skip-dns --skip-compose   # offline self-test
#
# Environment:
#   RMA_ALERT_WEBHOOK_URL  overrides the value in --alert-env
#
# Requirements: bash. DNS checks use getent; compose checks use docker via verify-compose.sh.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

ENV_FILE=prod.env
ALERT_ENV=/etc/aienabledrma/alert.env
SKIP_DNS=0
SKIP_COMPOSE=0

usage() {
    sed -n '2,18p' "$0" >&2
    exit 2
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file)
            [ "$#" -ge 2 ] || usage
            ENV_FILE=$2
            shift 2
            ;;
        --alert-env)
            [ "$#" -ge 2 ] || usage
            ALERT_ENV=$2
            shift 2
            ;;
        --skip-dns) SKIP_DNS=1; shift ;;
        --skip-compose) SKIP_COMPOSE=1; shift ;;
        -h|--help) usage ;;
        -*) echo "trial-preflight: unknown option $1" >&2; usage ;;
        *) ENV_FILE=$1; shift ;;
    esac
done

failures=0
ok() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

[ -f "$ENV_FILE" ] || { echo "trial-preflight: $ENV_FILE does not exist" >&2; exit 2; }

# The env file is the operator's own file, the same one compose reads with --env-file.
set -a
# shellcheck disable=SC1090
. "$ENV_FILE"
set +a

has_placeholder() {
    local lower=${1,,}
    case "$lower" in
        *replace-me*|*replace-with-*|*replace_me*|*change-me*|*changeme*|*your-key*|*your-secret*|*placeholder*) return 0 ;;
        *) return 1 ;;
    esac
}

is_public_hostname() {
    local host=$1 lower
    [ -n "$host" ] || return 1

    [[ "$host" =~ ^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$ ]] || return 1

    lower=${host,,}
    case "$lower" in
        localhost|*.localhost|example.com|*.example.com|*.example.org|*.example.net|*.example.test|*.test|*.invalid) return 1 ;;
        *) return 0 ;;
    esac
}

is_public_mailbox() {
    local mail=$1 domain lower
    [ -n "$mail" ] || return 1
    [[ "$mail" =~ ^[^@[:space:]]+@[^@[:space:]]+\.[^@[:space:]]+$ ]] || return 1

    domain=${mail#*@}
    lower=${domain,,}
    case "$lower" in
        example.com|example.org|example.net|*.example.com|*.example.org|*.example.net|*.test|*.invalid) return 1 ;;
        *) return 0 ;;
    esac
}

check_value() {
    local name=$1 value=${!1:-}
    if [ -z "$value" ]; then
        fail "$name is set" "copy deploy/prod.env.example to $ENV_FILE and fill this value in"
    elif has_placeholder "$value"; then
        fail "$name is not a placeholder" "the example value is still in $ENV_FILE"
    else
        ok "$name is set"
    fi
}

for name in \
    POSTGRES_USER POSTGRES_PASSWORD POSTGRES_DB \
    RMA_OPERATIONS_KEY RAG_ADMIN_KEY \
    OIDC_AUTHORITY OIDC_OPERATOR_CLIENT_ID OIDC_OPERATOR_CLIENT_SECRET MCP_CLIENT_ID MCP_AUDIT_HASH_KEY \
    STRIPE_SECRET_KEY STRIPE_WEBHOOK_SECRET \
    AI_PROVIDER; do
    check_value "$name"
done

if is_public_hostname "${RMA_WEB_HOST:-}" && is_public_hostname "${RMA_MCP_HOST:-}" \
    && [ "${RMA_WEB_HOST,,}" != "${RMA_MCP_HOST,,}" ]; then
    ok "RMA_WEB_HOST and RMA_MCP_HOST are real, distinct hostnames"
else
    fail "RMA_WEB_HOST and RMA_MCP_HOST are real, distinct hostnames" \
        "got RMA_WEB_HOST='${RMA_WEB_HOST:-}' and RMA_MCP_HOST='${RMA_MCP_HOST:-}'"
fi

if is_public_mailbox "${ACME_EMAIL:-}"; then
    ok "ACME_EMAIL is a real mailbox"
else
    fail "ACME_EMAIL is a real mailbox" "got '${ACME_EMAIL:-}'"
fi

case "${OIDC_AUTHORITY:-}" in
    https://*) ok "OIDC_AUTHORITY uses https" ;;
    *) fail "OIDC_AUTHORITY uses https" "got '${OIDC_AUTHORITY:-}'" ;;
esac

case "${AI_PROVIDER:-}" in
    example-local|"")
        fail "AI_PROVIDER is a real provider" "Production refuses the bundled example-local model" ;;
    openai-compatible)
        case "${AI_BASE_URL:-}" in
            https://*) ok "AI_BASE_URL uses https" ;;
            *) fail "AI_BASE_URL uses https" "got '${AI_BASE_URL:-}'" ;;
        esac
        ;;
    *) ok "AI_PROVIDER is '${AI_PROVIDER}'" ;;
esac

if [ -n "${STRIPE_PUBLISHABLE_KEY:-}" ]; then
    if has_placeholder "$STRIPE_PUBLISHABLE_KEY"; then
        fail "STRIPE_PUBLISHABLE_KEY is not a placeholder" "leave it empty or set the real key"
    else
        case "$STRIPE_PUBLISHABLE_KEY" in
            pk_test_*|pk_live_*) ok "STRIPE_PUBLISHABLE_KEY has a Stripe publishable-key prefix" ;;
            *) fail "STRIPE_PUBLISHABLE_KEY has a Stripe publishable-key prefix" "got a value that does not start pk_test_ or pk_live_" ;;
        esac
    fi
fi

alert_url=${RMA_ALERT_WEBHOOK_URL:-}
if [ -z "$alert_url" ] && [ -f "$ALERT_ENV" ]; then
    alert_url=$(sed -n 's/^[[:space:]]*RMA_ALERT_WEBHOOK_URL=//p' "$ALERT_ENV" | tail -n 1)
    alert_url=$(printf '%s' "$alert_url" | tr -d "\"'")
fi

case "$alert_url" in
    https://*)
        lower=${alert_url,,}
        case "$lower" in
            *example.com*|*example.org*|*example.net*|*example.test*)
                fail "RMA_ALERT_WEBHOOK_URL is a real receiver" "it still names a published example host" ;;
            *) ok "RMA_ALERT_WEBHOOK_URL is set (${ALERT_ENV} or the environment)" ;;
        esac
        ;;
    *)
        fail "RMA_ALERT_WEBHOOK_URL is a real https receiver" \
            "set it in $ALERT_ENV or the environment; a trial has no alert reader without it" ;;
esac

if [ "$SKIP_DNS" = 0 ]; then
    command -v getent >/dev/null 2>&1 || fail "DNS resolution can be checked" "getent is not available; run with --skip-dns only for an offline check"
    if command -v getent >/dev/null 2>&1; then
        for name in RMA_WEB_HOST RMA_MCP_HOST; do
            host=${!name}
            if getent hosts "$host" >/dev/null 2>&1; then
                ok "$name ($host) resolves in DNS"
            else
                fail "$name ($host) resolves in DNS" "point the name at this host before deployment"
            fi
        done
    fi
fi

if [ "$SKIP_COMPOSE" = 0 ]; then
    if ENV_FILE="$ENV_FILE" bash ./scripts/verify-compose.sh >/dev/null; then
        ok "the production pack resolves with $ENV_FILE"
    else
        fail "the production pack resolves with $ENV_FILE" "run ENV_FILE=$ENV_FILE scripts/verify-compose.sh to see the error"
    fi
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d problem(s). The trial is not ready.\n' "$failures" >&2
    exit 1
fi

printf '\nThe trial env is ready: hostnames, mailbox, secrets, alert receiver and pack checks passed.\n'
