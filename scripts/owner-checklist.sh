#!/usr/bin/env bash
#
# Report the owner-blocked checks in one place: every missing value for each check, and one
# command per check. It reads the same env file as trial-preflight and never sends a request or
# prints a secret value. A set of values is not a passed proof: run the command and the launch
# checklist. Check 5 asks DbAdmin validate-dataverse for the real Dataverse setting rules.
#
# Usage:
#   scripts/owner-checklist.sh
#   scripts/owner-checklist.sh prod.env --alert-env /etc/aienabledrma/alert.env
#   scripts/owner-checklist.sh --env-file prod.env --only 4
#   scripts/owner-checklist.sh --only 2 prod.env   # ready progress.md entry when check 2 is SET
#   scripts/owner-checklist.sh --state prod.env
#
# Options:
#   --only <n>     report check n only (from the Owner handover list). Check 2 uses the hostname and TLS from check 1.
#                  When check n has its values set, it prints the closing proof command, what
#                  to look for, and a ready progress.md entry, and names
#                  scripts/close-owner-check.sh to append and verify it. Check 4 lists the
#                  articles that still name docs-team.
#   --state        print one line per check, "<number> SET|OPEN", for scripts/handover-status.sh.
#   --fast         check value shapes only: skip the corpus review and the Dataverse validator.
#
# Environment:
#   RMA_EVAL_AI_BASE_URL, RMA_EVAL_AI_MODEL, RMA_EVAL_AI_API_KEY
#                         hosted eval values, read from the environment
#   DATAVERSE_BASE_URL, DATAVERSE_TENANT_ID, DATAVERSE_CLIENT_ID, DATAVERSE_CLIENT_SECRET
#                         Dataverse import values, from prod.env or the environment
#   REGISTRY_HOST, REGISTRY_USER, REGISTRY_TOKEN
#                         registry push values, from the environment
#   DOCKER                docker binary used for the Dataverse validator, default docker
#
# Check 4 runs scripts/corpus-sign.sh, which uses the pack's compose DbAdmin service and needs
# Docker Compose but no .NET SDK on the host. Check 5 runs DbAdmin validate-dataverse in the built
# migrate image with --no-build, so run scripts/prod-release.sh first.
#
# Exit: 0 when every check (or the check given to --only) has its required values, or when
# --state prints the states; 1 when a value is still open.
set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
# shellcheck source=scripts/validation-lib.sh
. "$REPO_ROOT/scripts/validation-lib.sh"
# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"

total_checks=$(handover_owner_check_count)
if [ "$total_checks" -le 0 ]; then
    echo "owner-checklist: docs/operations.md lists no owner checks" >&2
    exit 2
fi

ENV_FILE=prod.env
ALERT_ENV=/etc/aienabledrma/alert.env
ONLY=""
STATE_ONLY=0
FAST=0

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file) [ "$#" -ge 2 ] || usage 2; ENV_FILE=$2; shift 2 ;;
        --alert-env) [ "$#" -ge 2 ] || usage 2; ALERT_ENV=$2; shift 2 ;;
        --only)
            [ "$#" -ge 2 ] || usage 2
            ONLY=$2
            if ! is_positive_integer "$ONLY" || [ "$ONLY" -gt "$total_checks" ]; then
                echo "owner-checklist: --only needs a check number from 1 to $total_checks" >&2
                usage 2
            fi
            shift 2
            ;;
        --state) STATE_ONLY=1; shift ;;
        --fast) FAST=1; shift ;;
        -h|--help) usage 0 ;;
        -*) echo "owner-checklist: unknown option $1" >&2; usage 2 ;;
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

titles=("")
title_list=$(handover_owner_check_titles)
while IFS= read -r title_line; do
    [ -n "$title_line" ] || continue
    titles+=("${title_line#*. }")
done <<< "$title_list"
states=()
missing=()
commands=()
proofs=()
look_for=()
for number in $(seq 1 "$total_checks"); do
    states[$number]=""
    missing[$number]=""
    commands[$number]=""
    proofs[$number]=""
    look_for[$number]=""
done
docs_team_files=""

append_missing() {
    local current=$1 message=$2
    if [ -n "$current" ]; then
        printf '%s\n%s' "$current" "$message"
    else
        printf '%s' "$message"
    fi
}

# 1. Trial hostname, mailbox, DNS and TLS. Trial preflight owns the detailed rules; list every
# failed trial check in its order.
run_check_1() {
    local trial_missing=""
    if [ -f "$ENV_FILE" ]; then
        set +e
        preflight=$(bash scripts/trial-preflight.sh --env-file "$ENV_FILE" --alert-env "$ALERT_ENV" --skip-dns --skip-compose 2>&1)
        preflight_status=$?
        set -e
        if [ "$preflight_status" != 0 ]; then
            trial_missing=$(printf '%s\n' "$preflight" | awk '
                /^FAIL  / { sub(/^FAIL  /, ""); print; found=1 }
                END { if (!found) print "trial preflight did not pass" }')
        fi
    else
        trial_missing="$ENV_FILE does not exist; copy deploy/prod.env.example and fill it in"
    fi
    states[1]=SET
    if [ -n "$trial_missing" ]; then
        states[1]=OPEN
    fi
    missing[1]=$trial_missing
    commands[1]="scripts/trial-preflight.sh $ENV_FILE"
    local webhost=${RMA_WEB_HOST:-<web-host>}
    if ! is_public_hostname "${RMA_WEB_HOST:-}"; then
        webhost="<web-host>"
    fi
    proofs[1]="scripts/trial-preflight.sh $ENV_FILE; curl -sS -o /dev/null -w '%{http_code}\\n' \"https://$webhost/health/ready\"; scripts/alert-webhook.sh rma-route-test.service"
    look_for[1]="The trial env is ready, HTTP 200, and the receiver shows the alert"
}

# 2. Stripe test-mode keys and webhook signing secret.
run_check_2() {
    local stripe_missing=""
    if [ -z "${STRIPE_SECRET_KEY:-}" ] || has_placeholder "${STRIPE_SECRET_KEY:-}"; then
        stripe_missing=$(append_missing "$stripe_missing" "STRIPE_SECRET_KEY (test-mode key sk_test_...)")
    elif [[ "${STRIPE_SECRET_KEY:-}" != sk_test_* ]]; then
        stripe_missing=$(append_missing "$stripe_missing" "STRIPE_SECRET_KEY must be a test-mode key starting sk_test_")
    fi
    if [ -z "${STRIPE_WEBHOOK_SECRET:-}" ] || has_placeholder "${STRIPE_WEBHOOK_SECRET:-}"; then
        stripe_missing=$(append_missing "$stripe_missing" "STRIPE_WEBHOOK_SECRET (webhook endpoint signing secret whsec_...)")
    elif [[ "${STRIPE_WEBHOOK_SECRET:-}" != whsec_* ]]; then
        stripe_missing=$(append_missing "$stripe_missing" "STRIPE_WEBHOOK_SECRET must start whsec_")
    fi
    if [ -n "${STRIPE_PUBLISHABLE_KEY:-}" ] && { has_placeholder "${STRIPE_PUBLISHABLE_KEY:-}" || [[ "${STRIPE_PUBLISHABLE_KEY:-}" != pk_test_* ]]; }; then
        stripe_missing=$(append_missing "$stripe_missing" "STRIPE_PUBLISHABLE_KEY must be empty or start pk_test_ for test mode")
    fi
    states[2]=SET
    if [ -n "$stripe_missing" ]; then
        states[2]=OPEN
    fi
    missing[2]=$stripe_missing
    local webhost=${RMA_WEB_HOST:-<web-host>}
    if ! is_public_hostname "${RMA_WEB_HOST:-}"; then
        webhost="<web-host>"
    fi
    commands[2]="${env_prefix}scripts/fake-stripe-webhook.sh --url \"https://$webhost/payments/stripe/webhook\""
    look_for[2]="HTTP 200; then a paid test return, a dashboard test event and reconcile-payments --older-than 24 with no disagreement"
}

# 3. Hosted-provider eval values, from the environment the recording script reads.
run_check_3() {
    local eval_missing=""
    if ! is_real_https_url "${RMA_EVAL_AI_BASE_URL:-}"; then
        eval_missing=$(append_missing "$eval_missing" "RMA_EVAL_AI_BASE_URL (https endpoint ending in /v1)")
    fi
    if [ -z "${RMA_EVAL_AI_MODEL:-}" ]; then
        eval_missing=$(append_missing "$eval_missing" "RMA_EVAL_AI_MODEL (the provider model id)")
    fi
    if [ -z "${RMA_EVAL_AI_API_KEY:-}" ] || has_placeholder "${RMA_EVAL_AI_API_KEY:-}"; then
        eval_missing=$(append_missing "$eval_missing" "RMA_EVAL_AI_API_KEY (the provider bearer key)")
    fi
    states[3]=SET
    if [ -n "$eval_missing" ]; then
        states[3]=OPEN
    fi
    missing[3]=$eval_missing
    if [ "${states[3]}" = SET ]; then
        commands[3]="${env_prefix}scripts/record-measurement.sh triage --provider openai-compatible --base-url \"\$RMA_EVAL_AI_BASE_URL\" --model \"\$RMA_EVAL_AI_MODEL\" --index \"openai-compatible:\$RMA_EVAL_AI_MODEL\" --notes \"hosted-provider run\""
    else
        commands[3]="scripts/record-measurement.sh triage --provider openai-compatible --base-url \"https://<provider-host>/v1\" --model \"<model-name>\" --index \"openai-compatible:<model-name>\" --notes \"hosted-provider run\""
    fi
    look_for[3]="one new reviewed entry in eval/triage-golden.json"
}

# 4. Signed corpus review.
run_check_4() {
    local corpus_missing=""
    corpus_status=0
    if [ "$FAST" = 0 ]; then
        set +e
        bash scripts/corpus-review.sh >/dev/null 2>&1
        corpus_status=$?
        set -e
    fi
    docs_team_files=$(grep -rl '^reviewed_by:[[:space:]]*docs-team[[:space:]]*$' knowledge-base --include='*.md' 2>/dev/null | sort || true)
    if [ "$corpus_status" != 0 ]; then
        corpus_missing=$(append_missing "$corpus_missing" "re-read every CHANGED or NEW article, then sign it")
    fi
    if [ -n "$docs_team_files" ]; then
        corpus_missing=$(append_missing "$corpus_missing" "a named reviewer (the articles still name docs-team)")
    fi
    states[4]=SET
    if [ -n "$corpus_missing" ]; then
        states[4]=OPEN
    fi
    missing[4]=$corpus_missing
    commands[4]="scripts/corpus-sign.sh --env-file \"$ENV_FILE\" --by \"<reviewer-name>\" --apply"
    proofs[4]="scripts/corpus-review.sh"
    look_for[4]="exit 0 after signing the reviewed articles"
}

# 5. Dataverse CRM import. Missing values are listed first; once they are present, the real
# DbAdmin validate-dataverse check owns the URL, authority and placeholder rules.
run_check_5() {
    local dataverse_missing=""
    if [ -z "${DATAVERSE_BASE_URL:-}" ] || has_placeholder "${DATAVERSE_BASE_URL:-}"; then
        dataverse_missing=$(append_missing "$dataverse_missing" "DATAVERSE_BASE_URL (https://<org>.crm.dynamics.com)")
    fi
    if [ -z "${DATAVERSE_TENANT_ID:-}" ] || has_placeholder "${DATAVERSE_TENANT_ID:-}"; then
        dataverse_missing=$(append_missing "$dataverse_missing" "DATAVERSE_TENANT_ID (Entra tenant ID)")
    fi
    if [ -z "${DATAVERSE_CLIENT_ID:-}" ] || has_placeholder "${DATAVERSE_CLIENT_ID:-}"; then
        dataverse_missing=$(append_missing "$dataverse_missing" "DATAVERSE_CLIENT_ID (app registration client ID)")
    fi
    if [ -z "${DATAVERSE_CLIENT_SECRET:-}" ] || has_placeholder "${DATAVERSE_CLIENT_SECRET:-}"; then
        dataverse_missing=$(append_missing "$dataverse_missing" "DATAVERSE_CLIENT_SECRET (app registration client secret)")
    fi
    states[5]=SET
    if [ -n "$dataverse_missing" ]; then
        states[5]=OPEN
    elif [ "$FAST" = 0 ]; then
        local docker_bin=${DOCKER:-docker}
        if ! command -v "$docker_bin" >/dev/null 2>&1; then
            states[5]=OPEN
            dataverse_missing="Docker is needed to run the Dataverse validator (DbAdmin validate-dataverse)"
        else
            local dataverse_check dataverse_status
            set +e
            dataverse_check=$(MSYS_NO_PATHCONV=1 "$docker_bin" compose -f docker-compose.prod.yml \
                --env-file "$ENV_FILE" --profile ops run --rm --no-deps --no-build \
                migrate validate-dataverse 2>&1)
            dataverse_status=$?
            set -e
            if [ "$dataverse_status" != 0 ]; then
                states[5]=OPEN
                dataverse_missing=$(printf '%s\n' "$dataverse_check" | awk '
                    /^[[:space:]]+DATAVERSE_/ { sub(/^[[:space:]]+/, ""); print }')
                if [ -z "$dataverse_missing" ]; then
                    dataverse_missing="the Dataverse validator did not pass: $(printf '%s\n' "$dataverse_check" | tail -n 2 | tr '\n' ' ')"
                fi
            fi
        fi
    fi
    missing[5]=$dataverse_missing
    commands[5]="mkdir -p artifacts && docker compose -f docker-compose.prod.yml --env-file $ENV_FILE run --rm -v \"\$PWD/artifacts:/artifacts\" migrate kb-cases --dataverse --report /artifacts/dataverse-report.json"
    look_for[5]="the report lists prepared cases to review before --publish"
}

# 6. Registry push and second-host rotation.
run_check_6() {
    local registry_missing=""
    if [ -z "${REGISTRY_HOST:-}" ] || has_placeholder "${REGISTRY_HOST:-}"; then
        registry_missing=$(append_missing "$registry_missing" "REGISTRY_HOST (registry DNS name, without https://)")
    elif [[ "${REGISTRY_HOST:-}" == *://* ]]; then
        registry_missing=$(append_missing "$registry_missing" "REGISTRY_HOST must be a host name, not a URL")
    fi
    if [ -z "${REGISTRY_USER:-}" ] || has_placeholder "${REGISTRY_USER:-}"; then
        registry_missing=$(append_missing "$registry_missing" "REGISTRY_USER (registry user name)")
    fi
    if [ -z "${REGISTRY_TOKEN:-}" ] || has_placeholder "${REGISTRY_TOKEN:-}"; then
        registry_missing=$(append_missing "$registry_missing" "REGISTRY_TOKEN (registry push token or password)")
    fi
    states[6]=SET
    if [ -n "$registry_missing" ]; then
        states[6]=OPEN
    fi
    missing[6]=$registry_missing
    if [ "${states[6]}" = SET ]; then
        commands[6]="${env_prefix}scripts/push-images.sh"
    else
        commands[6]="REGISTRY_HOST=<registry-host> REGISTRY_USER=<registry-user> scripts/push-images.sh --dry-run"
    fi
    proofs[6]="scripts/second-host-preflight.sh $ENV_FILE; scripts/push-images.sh; the rotation steps in docs/operations.md Second-host preflight"
    look_for[6]="The second host is ready, then the old key answers 404 and the new key 200"
}

checks=()
for number in $(seq 1 "$total_checks"); do
    if [ -z "$ONLY" ] || [ "$ONLY" = "$number" ]; then
        checks+=("$number")
    fi
done
for number in "${checks[@]}"; do
    if declare -F "run_check_$number" >/dev/null 2>&1; then
        "run_check_$number"
    else
        # A check added to docs/operations.md without a checklist routine stays OPEN with a
        # message that says so; it is never reported as ready by accident.
        states[$number]=OPEN
        missing[$number]="scripts/owner-checklist.sh has no routine for check $number; add it for the check docs/operations.md lists"
        commands[$number]="docs/operations.md Owner handover check $number"
    fi
done

if [ "$STATE_ONLY" = 1 ]; then
    for number in "${checks[@]}"; do
        printf '%s %s\n' "$number" "${states[$number]}"
    done
    exit 0
fi

print_check() {
    local number=$1
    printf '\n[%s/%s] %s\n' "$number" "$total_checks" "${titles[$number]}"
    printf '  state: %s\n' "${states[$number]}"
    if [ "${states[$number]}" != SET ]; then
        printf '  missing:\n'
        local line
        while IFS= read -r line; do
            if [ -n "$line" ]; then
                printf '    - %s\n' "$line"
            fi
        done <<< "${missing[$number]}"
    fi
    printf '  command: %s\n' "${commands[$number]}"
    if [ "$number" = 4 ] && [ -n "$docs_team_files" ]; then
        printf '  articles still naming docs-team:\n'
        local article
        while IFS= read -r article; do
            if [ -n "$article" ]; then
                printf '    - %s\n' "$article"
            fi
        done <<< "$docs_team_files"
    fi
}

open_checks=0
for number in "${checks[@]}"; do
    print_check "$number"
    if [ "${states[$number]}" != SET ]; then
        open_checks=$((open_checks + 1))
    fi
done

if [ -n "$ONLY" ]; then
    if [ "$ONLY" = 2 ]; then
        printf '\nNote: check 2 uses the hostname and TLS from check 1; close check 1 first.\n'
    fi
    if [ "${states[$ONLY]}" = SET ]; then
        printf '\nclosing proof: %s\n' "${proofs[$ONLY]:-${commands[$ONLY]}}"
        printf 'look for: %s\n' "${look_for[$ONLY]}"
        printf '\ncheck %s has its values set. A set value is not a passed proof: run the closing proof, then add this entry to progress.md:\n\n' "$ONLY"
        printf '### %s (owner check %s closed)\n\n' "$(date -u +%F)" "$ONLY"
        printf -- '- Owner check %s closed: <what the proof printed>.\n' "$ONLY"
        printf '\nOr append and verify it with: scripts/close-owner-check.sh %s --proof "<what the proof printed>"\n' "$ONLY"
        exit 0
    fi
    printf '\ncheck %s is still open.\n' "$ONLY"
    exit 1
fi

printf '\n%d of %d owner checks have their values set; %d still open. A set value is not a passed proof: run each command and the launch checklist in docs/operations.md "Owner handover".\n' \
    "$((total_checks - open_checks))" "$total_checks" "$open_checks"
printf 'Use --only <n> for a ready progress.md entry after check n passes its closing proof.\n'

[ "$open_checks" -eq 0 ]
