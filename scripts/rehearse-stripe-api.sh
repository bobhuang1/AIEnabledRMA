#!/usr/bin/env bash
#
# Rehearse the Stripe PaymentIntents path for DbAdmin's payment sweeps against a fake local API,
# with no Stripe account or key. It starts a throwaway production pack with postgres, seeds demo
# data, adds two returns carrying transactions, and runs `reconcile-payments` and `audit-payments`
# through the Stripe gateway pointed at the fake endpoint.
#
# Expects one disagreement filed for review by reconcile-payments (provider captured, database
# expects authorised) and one matching return; audit-payments then reports [provider only] drift
# for the same return with no further change.
#
# Usage:
#   scripts/rehearse-stripe-api.sh
#
# Environment:
#   KEEP=1       leave the project, fake endpoint and working directory for inspection
#
# Requirements: docker with the compose plugin, bash, curl.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROJECT=rma-stripe-api-rehearsal
PACK="$REPO_ROOT/docker-compose.prod.yml"
CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector@sha256:484e838076e04939d27d3e176e91c86eea96236126023be8d3059761122e579f}
FAKE="rma-fake-stripe-$$"

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

dockerpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -m "$1"
    else
        printf '%s' "$1"
    fi
}

command -v docker >/dev/null 2>&1 || { echo "rehearse-stripe-api: docker is required" >&2; exit 2; }
command -v curl >/dev/null 2>&1 || { echo "rehearse-stripe-api: curl is required" >&2; exit 2; }
REAL_DOCKER=$(command -v docker)
if command -v cygpath >/dev/null 2>&1; then
    REAL_DOCKER=$(cygpath -u "$REAL_DOCKER")
fi

compose() {
    MSYS_NO_PATHCONV=1 "$REAL_DOCKER" compose -p "$PROJECT" \
        -f "$(dockerpath "$PACK")" --env-file "$(dockerpath "$ENV_FILE")" "$@"
}

cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: project %s, fake endpoint %s, working directory %s\n' "$PROJECT" "$FAKE" "$WORK"
        return
    fi

    "$REAL_DOCKER" rm -f "$FAKE" >/dev/null 2>&1 || true
    if [ -f "$ENV_FILE" ]; then
        compose down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    "$REAL_DOCKER" network rm "${PROJECT}_default" >/dev/null 2>&1 || true
    for image in $("$REAL_DOCKER" images --format '{{.Repository}}' 2>/dev/null \
        | grep "^${PROJECT}-" | sort -u); do
        "$REAL_DOCKER" image rm "$image" >/dev/null 2>&1 || true
    done
    rm -rf "$WORK" 2>/dev/null || true
}
trap cleanup EXIT

cat >"$ENV_FILE" <<'EOF'
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=stripe-api-rehearsal-db-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.stripe-rehearsal.invalid
RMA_MCP_HOST=mcp.stripe-rehearsal.invalid
ACME_EMAIL=ops@stripe-rehearsal.invalid
RMA_OPERATIONS_KEY=stripe-rehearsal-operator-key
OIDC_AUTHORITY=https://idp.stripe-rehearsal.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=stripe-rehearsal-oidc-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_test_rehearsal_secret
STRIPE_WEBHOOK_SECRET=whsec_rehearsal_secret
STRIPE_API_BASE_URL=http://fake-stripe:8080/
RAG_ADMIN_KEY=stripe-rehearsal-rag-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.stripe-rehearsal.invalid/v1
EOF
audit_key=$(printf 'stripe-api-rehearsal-audit-hash-key-1' | base64 | tr -d '\n')
printf 'MCP_AUDIT_HASH_KEY=%s\n' "$audit_key" >>"$ENV_FILE"

cat >"$WORK/Caddyfile" <<'EOF'
{
    admin off
    auto_https off
}
:8080 {
    log
    @health path /health
    handle @health {
        respond "ok" 200
    }
    @captured {
        method GET
        path /v1/payment_intents/pi_rehearsal_captured
        header Authorization "Bearer sk_test_rehearsal_secret"
    }
    handle @captured {
        header Content-Type application/json
        respond `{"id":"pi_rehearsal_captured","object":"payment_intent","status":"succeeded","amount":6900,"amount_received":6900,"currency":"usd","metadata":{"purpose":"Deposit"}}` 200
    }
    @authorized {
        method GET
        path /v1/payment_intents/pi_rehearsal_authorized
        header Authorization "Bearer sk_test_rehearsal_secret"
    }
    handle @authorized {
        header Content-Type application/json
        respond `{"id":"pi_rehearsal_authorized","object":"payment_intent","status":"requires_capture","amount":6900,"amount_received":0,"currency":"usd","metadata":{"purpose":"Deposit"}}` 200
    }
    handle {
        respond "not found or unauthorized" 404
    }
}
EOF

cat >"$WORK/rows.sql" <<'EOF'
INSERT INTO rma_requests
    (id, rma_number, customer_id, ship_to_address_id, status, kind, currency_code,
     shipping_charge, deposit_amount, payment_transaction_id, created_at_utc, updated_at_utc)
SELECT '22222222-2222-2222-2222-222222222221', 'RMA-2026-00101', c.id, a.id,
       2, 1, 'USD', 0.00, 69.00, 'pi_rehearsal_captured',
       now() - interval '2 hours', now() - interval '2 hours'
FROM customers c JOIN addresses a ON a.customer_id = c.id
WHERE c.external_customer_id = 'EXT-10001'
ORDER BY a.is_default DESC
LIMIT 1;

INSERT INTO rma_requests
    (id, rma_number, customer_id, ship_to_address_id, status, kind, currency_code,
     shipping_charge, deposit_amount, payment_transaction_id, created_at_utc, updated_at_utc)
SELECT '22222222-2222-2222-2222-222222222222', 'RMA-2026-00102', c.id, a.id,
       2, 1, 'USD', 0.00, 69.00, 'pi_rehearsal_authorized',
       now() - interval '2 hours', now() - interval '2 hours'
FROM customers c JOIN addresses a ON a.customer_id = c.id
WHERE c.external_customer_id = 'EXT-10001'
ORDER BY a.is_default DESC
LIMIT 1;
EOF

printf '\n== fake Stripe API rehearsal: reconcile-payments and audit-payments\n'

if ! compose build migrate >"$WORK/build.log" 2>&1; then
    fail "the migrate image builds" "$(tail -8 "$WORK/build.log" | tr '\n' ' ')"
    exit 1
fi
pass "migrate image builds"

if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
    fail "throwaway postgres starts" "$(tail -8 "$WORK/postgres.log" | tr '\n' ' ')"
    exit 1
fi

if ! MSYS_NO_PATHCONV=1 "$REAL_DOCKER" run -d --name "$FAKE" \
    --network "${PROJECT}_default" --network-alias fake-stripe \
    -p "127.0.0.1::8080" -v "$(dockerpath "$WORK"):/etc/caddy:ro" "$CADDY_IMAGE" \
    caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null; then
    fail "the fake Stripe API starts" "docker run for $CADDY_IMAGE failed"
    exit 1
fi

host_port=$("$REAL_DOCKER" port "$FAKE" 8080/tcp | head -n 1 | sed 's/.*://')
fake_ready=0
for _ in $(seq 1 40); do
    if curl -fsS "http://127.0.0.1:$host_port/health" >/dev/null 2>&1; then
        fake_ready=1
        break
    fi
    sleep 0.5
done
if [ "$fake_ready" != 1 ]; then
    fail "the fake Stripe API answers" "http://127.0.0.1:$host_port/health did not answer"
    exit 1
fi
pass "fake Stripe API answers on the throwaway network"

if ! compose run --rm -T \
    -e ASPNETCORE_ENVIRONMENT=Development \
    -e Embeddings__Provider=hashing \
    --no-deps migrate seed >"$WORK/seed.log" 2>&1; then
    fail "the throwaway database migrates and seeds" "$(tail -12 "$WORK/seed.log" | tr '\n' ' ')"
    exit 1
fi

if ! compose exec -T postgres psql -U rmauser -d rmaprod -v ON_ERROR_STOP=1 \
    <"$WORK/rows.sql" >"$WORK/rows.log" 2>&1; then
    fail "the rehearsal returns are inserted" "$(tail -8 "$WORK/rows.log" | tr '\n' ' ')"
    exit 1
fi

if reconcile_out=$(compose run --rm -T \
    -e ASPNETCORE_ENVIRONMENT=Development \
    -e Embeddings__Provider=hashing \
    --no-deps reconcile-payments reconcile-payments --older-than 1 --take 10 2>"$WORK/reconcile.err"); then
    if printf '%s\n' "$reconcile_out" | grep -q 'checked:     2' \
        && printf '%s\n' "$reconcile_out" | grep -q 'agreed:      1' \
        && printf '%s\n' "$reconcile_out" | grep -q 'disagreed:   1' \
        && printf '%s\n' "$reconcile_out" | grep -q '1 disagreement(s) filed for review.'; then
        pass "reconcile-payments checked two returns, agreed on one and filed one disagreement"
    else
        fail "reconcile-payments reports the expected counts" "$(printf '%s\n' "$reconcile_out" | tr '\n' ' ')"
    fi
else
    fail "reconcile-payments completes" "$(cat "$WORK/reconcile.err" 2>/dev/null | tail -8 | tr '\n' ' ')"
fi

review_count=$(compose exec -T postgres psql -U rmauser -d rmaprod -tAc \
    "select count(*) from review_items where source='payment-mismatch';" 2>/dev/null | tr -d '[:space:]' || true)
if [ "$review_count" = 1 ]; then
    pass "reconcile-payments filed exactly one review item"
else
    fail "reconcile-payments filed exactly one review item" "count was '$review_count'"
fi

set +e
audit_out=$(compose run --rm -T \
    -e ASPNETCORE_ENVIRONMENT=Development \
    -e Embeddings__Provider=hashing \
    --no-deps reconcile-payments audit-payments --take 10 2>"$WORK/audit.err")
audit_status=$?
set -e

if [ "$audit_status" = 3 ] \
    && printf '%s\n' "$audit_out" | grep -q 'checked:     2' \
    && printf '%s\n' "$audit_out" | grep -q 'in step:     1' \
    && printf '%s\n' "$audit_out" | grep -q 'drifted:     1' \
    && printf '%s\n' "$audit_out" | grep -q '\[provider only\] RMA-2026-00101' \
    && printf '%s\n' "$audit_out" | grep -q 'nothing was changed.'; then
    pass "audit-payments exits 3 and reports one provider-only drift without changing anything"
else
    fail "audit-payments reports one provider-only drift" \
        "exit=$audit_status output=$(printf '%s\n' "$audit_out" | tr '\n' ' ') error=$(tail -8 "$WORK/audit.err" 2>/dev/null | tr '\n' ' ')"
fi

logs=$("$REAL_DOCKER" logs "$FAKE" 2>&1 || true)
if printf '%s' "$logs" | grep -Fq '/v1/payment_intents/pi_rehearsal_captured' \
    && printf '%s' "$logs" | grep -Fq '/v1/payment_intents/pi_rehearsal_authorized'; then
    pass "both PaymentIntent lookups reached the fake API with the configured test key"
else
    fail "both PaymentIntent lookups reached the fake API" "request log did not show both lookups"
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

printf '\nall fake Stripe API rehearsal checks passed\n'
