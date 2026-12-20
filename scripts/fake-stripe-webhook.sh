#!/usr/bin/env bash
#
# Send one locally signed Stripe webhook event to a host, to prove the signature path without a
# Stripe account. The payload has the shape StripeWebhookReader reads, and the Stripe-Signature
# header is the same HMAC-SHA256 a Stripe endpoint sends.
#
# Usage:
#   scripts/fake-stripe-webhook.sh --url http://127.0.0.1:5080/payments/stripe/webhook --dry-run
#   scripts/fake-stripe-webhook.sh --url https://returns.example.test/payments/stripe/webhook
#   scripts/fake-stripe-webhook.sh --url ... --event-type charge.refunded --event-id evt_local_1
#
# Options:
#   --url URL           webhook endpoint; or set RMA_WEBHOOK_URL. Required.
#   --secret SECRET     signing secret; or set STRIPE_WEBHOOK_SECRET. Required. Never printed.
#   --event-type TYPE   event type, default payment_intent.payment_failed.
#                       The five handled types have a complete payload; another non-empty type sends
#                       an empty data object and records the delivery with no action.
#   --event-id ID       event id, default evt_local_test_<epoch>.
#   --timestamp SECONDS Unix timestamp to sign with, default now. Useful for a repeatable test.
#   --dry-run           print the JSON payload and Stripe-Signature header; do not POST.
#   -h, --help          show this usage.
#
# Environment:
#   RMA_WEBHOOK_URL        endpoint when --url is not given.
#   STRIPE_WEBHOOK_SECRET  signing secret when --secret is not given.
#
# Requirements: bash, curl for a POST, openssl for the signature.
# Exit status is non-zero when curl fails or the host answers anything other than 200.

set -euo pipefail

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-0}"
}

url=${RMA_WEBHOOK_URL:-}
secret=${STRIPE_WEBHOOK_SECRET:-}
event_type="payment_intent.payment_failed"
event_id=""
timestamp=""
dry_run=0

while [ "$#" -gt 0 ]; do
    case "$1" in
        --url)
            [ "$#" -ge 2 ] || { echo "fake-stripe-webhook: --url needs a URL." >&2; usage 2; }
            url=$2
            shift 2
            ;;
        --secret)
            [ "$#" -ge 2 ] || { echo "fake-stripe-webhook: --secret needs a value." >&2; usage 2; }
            secret=$2
            shift 2
            ;;
        --event-type)
            [ "$#" -ge 2 ] || { echo "fake-stripe-webhook: --event-type needs a value." >&2; usage 2; }
            event_type=$2
            shift 2
            ;;
        --event-id)
            [ "$#" -ge 2 ] || { echo "fake-stripe-webhook: --event-id needs a value." >&2; usage 2; }
            event_id=$2
            shift 2
            ;;
        --timestamp)
            [ "$#" -ge 2 ] || { echo "fake-stripe-webhook: --timestamp needs unix seconds." >&2; usage 2; }
            timestamp=$2
            shift 2
            ;;
        --dry-run) dry_run=1; shift ;;
        -h|--help) usage 0 ;;
        *) echo "fake-stripe-webhook: unknown option $1" >&2; usage 2 ;;
    esac
done

if [ -z "$url" ]; then
    echo "fake-stripe-webhook: --url or RMA_WEBHOOK_URL is required." >&2
    exit 2
fi

case "$url" in
    https://*|http://localhost:*|http://127.0.0.1:*|http://\[::1\]:*) ;;
    *) echo "fake-stripe-webhook: URL must be https://, or http://localhost / http://127.0.0.1." >&2; exit 2 ;;
esac

url_host=${url#*://}
url_host=${url_host%%/*}
url_host=${url_host#*@}
url_host=${url_host%%:*}
lower_host=${url_host,,}
case "$lower_host" in
    example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|example.invalid|*.example.invalid|*.example|*replace-me*|*replace-with-*|*placeholder*)
        echo "fake-stripe-webhook: URL names a published example or placeholder host; refusing." >&2
        exit 2
        ;;
esac

if [ -z "$secret" ]; then
    echo "fake-stripe-webhook: --secret or STRIPE_WEBHOOK_SECRET is required." >&2
    exit 2
fi

if ! [[ "$event_type" =~ ^[A-Za-z0-9_.-]+$ ]]; then
    echo "fake-stripe-webhook: event type must contain only letters, digits, dots, underscores or hyphens." >&2
    exit 2
fi

if [ -z "$event_id" ]; then
    event_id="evt_local_test_$(date +%s)"
fi

if ! [[ "$event_id" =~ ^[A-Za-z0-9_.-]+$ ]]; then
    echo "fake-stripe-webhook: event id must contain only letters, digits, dots, underscores or hyphens." >&2
    exit 2
fi

if [ -z "$timestamp" ]; then
    timestamp=$(date +%s)
fi

if ! [[ "$timestamp" =~ ^[0-9]+$ ]]; then
    echo "fake-stripe-webhook: --timestamp must be unix seconds." >&2
    exit 2
fi

command -v openssl >/dev/null 2>&1 || { echo "fake-stripe-webhook: openssl is required." >&2; exit 2; }

rma_number="RMA-LOCAL-0001"
intent_id="pi_local_test_$timestamp"
charge_id="ch_local_test_$timestamp"
refund_id="re_local_test_$timestamp"
dispute_id="dp_local_test_$timestamp"

case "$event_type" in
    payment_intent.payment_failed|payment_intent.canceled)
        payload=$(printf '{"id":"%s","type":"%s","data":{"object":{"id":"%s","object":"payment_intent","metadata":{"rma_number":"%s"}}}}' \
            "$event_id" "$event_type" "$intent_id" "$rma_number")
        ;;
    charge.refunded)
        payload=$(printf '{"id":"%s","type":"%s","data":{"object":{"id":"%s","object":"charge","payment_intent":"%s","amount_refunded":1000,"currency":"usd","metadata":{"rma_number":"%s"},"refunds":{"data":[{"id":"%s","object":"refund","status":"succeeded","created":%s}]}}}}' \
            "$event_id" "$event_type" "$charge_id" "$intent_id" "$rma_number" "$refund_id" "$timestamp")
        ;;
    charge.dispute.created|charge.dispute.closed)
        dispute_status="needs_response"
        [ "$event_type" = "charge.dispute.closed" ] && dispute_status="lost"
        payload=$(printf '{"id":"%s","type":"%s","data":{"object":{"id":"%s","object":"dispute","payment_intent":"%s","status":"%s","amount":1000,"currency":"usd","metadata":{"rma_number":"%s"}}}}' \
            "$event_id" "$event_type" "$dispute_id" "$intent_id" "$dispute_status" "$rma_number")
        ;;
    *)
        payload=$(printf '{"id":"%s","type":"%s","data":{"object":{}}}' "$event_id" "$event_type")
        ;;
esac

signature=$(printf '%s.%s' "$timestamp" "$payload" | openssl dgst -sha256 -hmac "$secret" | awk '{print $NF}' | tr 'A-F' 'a-f')
header="t=$timestamp,v1=$signature"

if [ "$dry_run" = 1 ]; then
    printf 'payload=%s\n' "$payload"
    printf 'Stripe-Signature: %s\n' "$header"
    echo "fake-stripe-webhook: dry run, not posted to $url_host."
    exit 0
fi

command -v curl >/dev/null 2>&1 || { echo "fake-stripe-webhook: curl is required." >&2; exit 2; }

status=$(curl -sS -o /dev/null -w '%{http_code}' -X POST \
    -H 'Content-Type: application/json' \
    -H "Stripe-Signature: $header" \
    --data-binary "$payload" \
    "$url") || {
    echo "fake-stripe-webhook: request to $url_host failed." >&2
    exit 1
}

printf 'fake-stripe-webhook: %s to %s answered HTTP %s\n' "$event_type" "$url_host" "$status"

if [ "$status" != 200 ]; then
    echo "fake-stripe-webhook: expected HTTP 200; a Stripe-configured host refuses a bad signature or payload." >&2
    exit 1
fi
