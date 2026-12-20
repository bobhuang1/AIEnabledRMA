#!/usr/bin/env bash
#
# Report the six owner-blocked checks in one place: what value is missing first, and one command per
# check. It reads the same env file as trial-preflight and never sends a request or prints a secret
# value. A set of values is not a passed proof: run the command and the launch checklist.
#
# Usage:
#   scripts/owner-checklist.sh
#   scripts/owner-checklist.sh prod.env --alert-env /etc/aienabledrma/alert.env
#   scripts/owner-checklist.sh --env-file prod.env --reviewer "Real Reviewer Name"
#
# Environment:
#   RMA_EVAL_AI_BASE_URL, RMA_EVAL_AI_MODEL, RMA_EVAL_AI_API_KEY
#                         hosted eval values, read from the environment
#   DATAVERSE_BASE_URL, DATAVERSE_TENANT_ID, DATAVERSE_CLIENT_ID, DATAVERSE_CLIENT_SECRET
#                         Dataverse import values, from prod.env or the environment
#   REGISTRY_HOST, REGISTRY_USER, REGISTRY_TOKEN
#                         registry push values, from the environment
#
# Check 4 runs scripts/corpus-sign.sh, which uses the pack's compose DbAdmin service and needs
# Docker Compose but no .NET SDK on the host.
#
# Exit: 0 when all six checks have their required values, 1 when any value is still open.
set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

ENV_FILE=prod.env
ALERT_ENV=/etc/aienabledrma/alert.env
REVIEWER=""

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit 2
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file) [ "$#" -ge 2 ] || usage; ENV_FILE=$2; shift 2 ;;
        --alert-env) [ "$#" -ge 2 ] || usage; ALERT_ENV=$2; shift 2 ;;
        --reviewer) [ "$#" -ge 2 ] || usage; REVIEWER=$2; shift 2 ;;
        -h|--help) usage ;;
        -*) echo "owner-checklist: unknown option $1" >&2; usage ;;
        *) ENV_FILE=$1; shift ;;
    esac
done

if [ -f "$ENV_FILE" ]; then
    set -a
    # shellcheck disable=SC1090
    . "$ENV_FILE"
    set +a
fi

env_prefix="set -a; . \"$ENV_FILE\"; set +a; "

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
        localhost|*.localhost|example.com|*.example.com|*.example.org|*.example.net|*.example.test|*.test|*.invalid|*.example) return 1 ;;
        *) return 0 ;;
    esac
}

is_real_url() {
    local url=$1 host lower
    [[ "$url" == https://* ]] || return 1
    host=${url#*://}
    host=${host%%/*}
    host=${host%%:*}
    host=${host#*@}
    lower=${host,,}
    [ -n "$lower" ] || return 1
    case "$lower" in
        localhost|*.localhost|example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|example.invalid|*.example.invalid|*.example|*.test|*.invalid|*replace-me*|*replace-with-*|*placeholder*) return 1 ;;
        *) return 0 ;;
    esac
}

open_checks=0
print_check() {
    local number=$1 title=$2 state=$3 missing=$4 command=$5
    printf '\n[%s/6] %s\n' "$number" "$title"
    printf '  state: %s\n' "$state"
    if [ "$state" != SET ]; then
        printf '  first missing: %s\n' "$missing"
        open_checks=$((open_checks + 1))
    fi
    printf '  command: %s\n' "$command"
}

# 1. Trial hostname, mailbox, DNS and TLS. Trial preflight owns the detailed rules; read its first
# failure instead of repeating every check here.
trial_state=SET
trial_missing=""
if [ -f "$ENV_FILE" ]; then
    set +e
    preflight=$(bash scripts/trial-preflight.sh --env-file "$ENV_FILE" --alert-env "$ALERT_ENV" --skip-dns --skip-compose 2>&1)
    preflight_status=$?
    set -e
    if [ "$preflight_status" != 0 ]; then
        trial_state=OPEN
        trial_missing=$(printf '%s\n' "$preflight" | awk '
            /^FAIL  / { sub(/^FAIL  /, ""); print; found=1; exit }
            END { if (!found) print "trial preflight did not pass" }')
    fi
else
    trial_state=OPEN
    trial_missing="$ENV_FILE does not exist; copy deploy/prod.env.example and fill it in"
fi
print_check 1 "Trial hostname, mailbox, DNS and TLS" "$trial_state" "$trial_missing" \
    "scripts/trial-preflight.sh $ENV_FILE"

# 2. Stripe test-mode keys and webhook signing secret.
stripe_state=SET
stripe_missing=""
if [ -z "${STRIPE_SECRET_KEY:-}" ] || has_placeholder "${STRIPE_SECRET_KEY:-}"; then
    stripe_state=OPEN; stripe_missing="STRIPE_SECRET_KEY (test-mode key sk_test_...)"
elif [[ "${STRIPE_SECRET_KEY:-}" != sk_test_* ]]; then
    stripe_state=OPEN; stripe_missing="STRIPE_SECRET_KEY must be a test-mode key starting sk_test_"
elif [ -z "${STRIPE_WEBHOOK_SECRET:-}" ] || has_placeholder "${STRIPE_WEBHOOK_SECRET:-}"; then
    stripe_state=OPEN; stripe_missing="STRIPE_WEBHOOK_SECRET (webhook endpoint signing secret whsec_...)"
elif [[ "${STRIPE_WEBHOOK_SECRET:-}" != whsec_* ]]; then
    stripe_state=OPEN; stripe_missing="STRIPE_WEBHOOK_SECRET must start whsec_"
elif [ -n "${STRIPE_PUBLISHABLE_KEY:-}" ] && { has_placeholder "${STRIPE_PUBLISHABLE_KEY:-}" || [[ "${STRIPE_PUBLISHABLE_KEY:-}" != pk_test_* ]]; }; then
    stripe_state=OPEN; stripe_missing="STRIPE_PUBLISHABLE_KEY must be empty or start pk_test_ for test mode"
fi
webhost=${RMA_WEB_HOST:-<web-host>}
if ! is_public_hostname "${RMA_WEB_HOST:-}"; then
    webhost="<web-host>"
fi
stripe_command="${env_prefix}scripts/fake-stripe-webhook.sh --url \"https://$webhost/payments/stripe/webhook\" --secret \"\$STRIPE_WEBHOOK_SECRET\""
print_check 2 "Stripe test-mode run and webhook" "$stripe_state" "$stripe_missing" "$stripe_command"

# 3. Hosted-provider eval values, from the environment the recording script reads.
eval_state=SET
eval_missing=""
if ! is_real_url "${RMA_EVAL_AI_BASE_URL:-}"; then
    eval_state=OPEN; eval_missing="RMA_EVAL_AI_BASE_URL (https endpoint ending in /v1)"
elif [ -z "${RMA_EVAL_AI_MODEL:-}" ]; then
    eval_state=OPEN; eval_missing="RMA_EVAL_AI_MODEL (the provider model id)"
elif [ -z "${RMA_EVAL_AI_API_KEY:-}" ] || has_placeholder "${RMA_EVAL_AI_API_KEY:-}"; then
    eval_state=OPEN; eval_missing="RMA_EVAL_AI_API_KEY (the provider bearer key)"
fi
if [ "$eval_state" = SET ]; then
    eval_command="${env_prefix}scripts/record-measurement.sh triage --provider openai-compatible --base-url \"\$RMA_EVAL_AI_BASE_URL\" --model \"\$RMA_EVAL_AI_MODEL\" --index \"openai-compatible:\$RMA_EVAL_AI_MODEL\" --notes \"hosted-provider run\""
else
    eval_command="scripts/record-measurement.sh triage --provider openai-compatible --base-url \"https://<provider-host>/v1\" --model \"<model-name>\" --index \"openai-compatible:<model-name>\" --notes \"hosted-provider run\""
fi
print_check 3 "Hosted-provider eval run" "$eval_state" "$eval_missing" "$eval_command"

# 4. Signed corpus review.
corpus_state=SET
corpus_missing=""
set +e
bash scripts/corpus-review.sh >/dev/null 2>&1
corpus_status=$?
set -e
synthetic_reviewer=$(grep -rl '^reviewed_by:[[:space:]]*docs-team[[:space:]]*$' knowledge-base --include='*.md' 2>/dev/null | head -n 1 || true)
if [ -n "${REVIEWER:-}" ]; then
    reviewer_lower=${REVIEWER,,}
    case "$reviewer_lower" in
        ""|docs-team|*replace-me*|*replace-with-*|*replace_me*|*placeholder*|*example*)
            corpus_state=OPEN; corpus_missing="--reviewer must be a real person's name, not '$REVIEWER'"
            ;;
    esac
fi
if [ "$corpus_state" = SET ] && [ "$corpus_status" != 0 ]; then
    corpus_state=OPEN; corpus_missing="re-read every CHANGED or NEW article, then sign it"
elif [ "$corpus_state" = SET ] && [ -n "$synthetic_reviewer" ]; then
    corpus_state=OPEN; corpus_missing="a named reviewer (the articles still name docs-team)"
fi
if [ -n "$REVIEWER" ]; then
    corpus_command="scripts/corpus-sign.sh --env-file \"$ENV_FILE\" --by \"$REVIEWER\" --apply"
else
    corpus_command="scripts/corpus-sign.sh --env-file \"$ENV_FILE\" --by \"<reviewer-name>\" --apply"
fi
print_check 4 "Signed corpus review" "$corpus_state" "$corpus_missing" "$corpus_command"

# 5. Dataverse CRM import.
dataverse_state=SET
dataverse_missing=""
if ! is_real_url "${DATAVERSE_BASE_URL:-}"; then
    dataverse_state=OPEN; dataverse_missing="DATAVERSE_BASE_URL (https://<org>.crm.dynamics.com)"
elif [ -z "${DATAVERSE_TENANT_ID:-}" ] || has_placeholder "${DATAVERSE_TENANT_ID:-}"; then
    dataverse_state=OPEN; dataverse_missing="DATAVERSE_TENANT_ID (Entra tenant ID)"
elif [ -z "${DATAVERSE_CLIENT_ID:-}" ] || has_placeholder "${DATAVERSE_CLIENT_ID:-}"; then
    dataverse_state=OPEN; dataverse_missing="DATAVERSE_CLIENT_ID (app registration client ID)"
elif [ -z "${DATAVERSE_CLIENT_SECRET:-}" ] || has_placeholder "${DATAVERSE_CLIENT_SECRET:-}"; then
    dataverse_state=OPEN; dataverse_missing="DATAVERSE_CLIENT_SECRET (app registration client secret)"
fi
dataverse_command="mkdir -p artifacts && docker compose -f docker-compose.prod.yml --env-file $ENV_FILE run --rm -v \"\$PWD/artifacts:/artifacts\" migrate kb-cases --dataverse --report /artifacts/dataverse-report.json"
print_check 5 "Dataverse CRM import" "$dataverse_state" "$dataverse_missing" "$dataverse_command"

# 6. Registry push and second-host rotation.
registry_state=SET
registry_missing=""
if [ -z "${REGISTRY_HOST:-}" ] || has_placeholder "${REGISTRY_HOST:-}"; then
    registry_state=OPEN; registry_missing="REGISTRY_HOST (registry DNS name, without https://)"
elif [[ "${REGISTRY_HOST:-}" == *://* ]]; then
    registry_state=OPEN; registry_missing="REGISTRY_HOST must be a host name, not a URL"
elif [ -z "${REGISTRY_USER:-}" ] || has_placeholder "${REGISTRY_USER:-}"; then
    registry_state=OPEN; registry_missing="REGISTRY_USER (registry user name)"
elif [ -z "${REGISTRY_TOKEN:-}" ] || has_placeholder "${REGISTRY_TOKEN:-}"; then
    registry_state=OPEN; registry_missing="REGISTRY_TOKEN (registry push token or password)"
fi
if [ "$registry_state" = SET ]; then
    registry_command="${env_prefix}scripts/push-images.sh"
else
    registry_command="REGISTRY_HOST=<registry-host> REGISTRY_USER=<registry-user> scripts/push-images.sh --dry-run"
fi
print_check 6 "Registry push and second-host key rotation" "$registry_state" "$registry_missing" "$registry_command"

printf '\n%d of 6 owner checks have their values set; %d still open. A set value is not a passed proof: run each command and the launch checklist in docs/operations.md "Owner handover".\n' \
    "$((6 - open_checks))" "$open_checks"

[ "$open_checks" -eq 0 ]
