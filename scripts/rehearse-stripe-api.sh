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

PROJECT=rma-stripe-api-rehearsal-$$
PACK="$REPO_ROOT/docker-compose.prod.yml"
CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector@sha256:484e838076e04939d27d3e176e91c86eea96236126023be8d3059761122e579f}
FAKE="rma-fake-stripe-$$"

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"

. "$REPO_ROOT/scripts/rehearsal-lib.sh"
REHEARSAL_KEEP_NOTE="fake endpoint $FAKE"
FAKE_ALIAS=fake-stripe
rehearsal_init rehearse-stripe-api

rehearsal_write_env stripe-rehearsal
printf 'STRIPE_API_BASE_URL=http://fake-stripe:8080/\n' >>"$ENV_FILE"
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
        header Authorization "Bearer sk_test_stripe_rehearsal_key"
    }
    handle @captured {
        header Content-Type application/json
        respond `{"id":"pi_rehearsal_captured","object":"payment_intent","status":"succeeded","amount":6900,"amount_received":6900,"currency":"usd","metadata":{"purpose":"Deposit"}}` 200
    }
    @authorized {
        method GET
        path /v1/payment_intents/pi_rehearsal_authorized
        header Authorization "Bearer sk_test_stripe_rehearsal_key"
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

rehearsal_prepare_database

rehearsal_start_fake_endpoint "fake Stripe API"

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

logs=$(rehearsal_fake_logs)
if printf '%s' "$logs" | grep -Fq '/v1/payment_intents/pi_rehearsal_captured' \
    && printf '%s' "$logs" | grep -Fq '/v1/payment_intents/pi_rehearsal_authorized'; then
    pass "both PaymentIntent lookups reached the fake API with the configured test key"
else
    fail "both PaymentIntent lookups reached the fake API" "request log did not show both lookups"
fi

rehearsal_finish "all fake Stripe API rehearsal checks passed"
