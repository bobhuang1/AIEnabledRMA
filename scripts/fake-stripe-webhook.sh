#!/usr/bin/env bash
#
# Send one locally signed Stripe webhook event to a host, to prove the signature path without a
# Stripe account. The payload has the shape StripeWebhookReader reads, and the Stripe-Signature
# header is the same HMAC-SHA256 a Stripe endpoint sends.
#
# Usage:
#   scripts/fake-stripe-webhook.sh --url http://127.0.0.1:5080/payments/stripe/webhook --dry-run
#   scripts/fake-stripe-webhook.sh --url https://returns.rma-trial.net/payments/stripe/webhook
#   scripts/fake-stripe-webhook.sh --url ... --event-type invoice.paid --event-id evt_local_1
#
# Options:
#   --url URL           webhook endpoint; or set RMA_WEBHOOK_URL. Required.
#   --event-type TYPE   event type, default payment_intent.payment_failed. Other types send an empty
#                       data object and record the delivery with no action.
#   --event-id ID       event id, default evt_local_test_<epoch>.
#   --timestamp SECONDS Unix timestamp to sign with, default now. Useful for a repeatable test.
#   --dry-run           print the JSON payload and Stripe-Signature header; do not POST.
#   -h, --help          show this usage.
#
# Environment:
#   RMA_WEBHOOK_URL        endpoint when --url is not given.
#   STRIPE_WEBHOOK_SECRET  signing secret. Required; never printed.
#
# Requirements: bash, curl for a POST, openssl for the signature.
# Exit status is non-zero when curl fails or the host answers anything other than 200.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
. "$REPO_ROOT/scripts/validation-lib.sh"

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
if is_example_host "$url_host"; then
    echo "fake-stripe-webhook: URL names a published example or placeholder host; refusing." >&2
    exit 2
fi

if [ -z "$secret" ]; then
    echo "fake-stripe-webhook: STRIPE_WEBHOOK_SECRET is required." >&2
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

if [ "$event_type" = "payment_intent.payment_failed" ]; then
    payload=$(printf '{"id":"%s","type":"%s","data":{"object":{"id":"%s","object":"payment_intent","metadata":{"rma_number":"%s"}}}}' \
        "$event_id" "$event_type" "$intent_id" "$rma_number")
else
    payload=$(printf '{"id":"%s","type":"%s","data":{"object":{}}}' "$event_id" "$event_type")
fi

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
