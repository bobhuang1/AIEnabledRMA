#!/usr/bin/env bash
#
# Drives the front door of a running pack over HTTP and checks the properties a browser would rely on.
#
# This is not a browser test and does not pretend to be one: no JavaScript runs, so the Stripe Elements
# form, the wizard's client-side validation and every script the Content-Security-Policy allows are
# outside it. What it does check is the layer under those - the routes answer, the security headers are
# on the response, the operator endpoints refuse a caller without the key and allow one with it, and
# the payment webhook refuses an unsigned post - because a browser fails first when one of them is
# wrong, and the failure it reports ("something went wrong") names none of them.
#
# Usage:
#   RMA_BASE_URL=https://returns.example.com RMA_OPERATIONS_KEY=... scripts/smoke-front-door.sh
#
# Environment:
#   RMA_BASE_URL          base URL of the web host, no trailing slash. Default http://127.0.0.1:8080.
#   RMA_OPERATIONS_KEY    the operator key; the two /metrics checks run only when it is set, because a
#                         check that needs a key must not pass by being skipped.
#   TIMEOUT_SECONDS       per-request timeout, default 10.
#
# It changes nothing: every request is a GET except the webhook probe, which is a POST the host refuses
# before any payment code runs. Do not point it at a host whose payment provider is live unless you are
# happy that one unsigned webhook is refused there.
#
# Requirements: curl.

set -euo pipefail

BASE=${RMA_BASE_URL:-http://127.0.0.1:8080}
BASE=${BASE%/}
TIMEOUT=${TIMEOUT_SECONDS:-10}

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

# The status code and the response headers of one request, kept apart so a check can look at either.
fetch() {
    local url=$1
    shift

    curl -sS --max-time "$TIMEOUT" -o /dev/null -D - "$@" "$url" 2>/dev/null \
        | tr -d '\r' || true
}

status_of() {
    local url=$1
    shift

    curl -sS --max-time "$TIMEOUT" -o /dev/null -w '%{http_code}' "$@" "$url" 2>/dev/null || printf '000'
}

printf '== front door at %s\n\n' "$BASE"

if [ "$(status_of "$BASE/health/ready")" = "200" ]; then
    pass "/health/ready answers 200: the database is reachable"
else
    fail "/health/ready answers 200" "got $(status_of "$BASE/health/ready"); the pack is not ready and nothing below will be"
fi

home=$(fetch "$BASE/")
code=$(printf '%s\n' "$home" | sed -n '1s/.* \([0-9][0-9][0-9]\) .*/\1/p')

if [ "$code" = "200" ]; then
    pass "the customer page answers 200"
else
    fail "the customer page answers 200" "got '$code'"
fi

# The headers a browser enforces. A page that loads without them works exactly as it did before they
# existed, which is why their absence is a silent regression.
for header in "content-security-policy" "x-frame-options" "x-content-type-options" "referrer-policy"; do
    if printf '%s\n' "$home" | grep -qi "^$header:"; then
        pass "the customer page sends $header"
    else
        fail "the customer page sends $header" "the response had no $header line"
    fi
done

# Stripe Elements needs https://js.stripe.com in script-src and frame-src, and the CSP that shipped
# before the card form allows neither. The check follows the header rather than guessing: it requires
# that whatever the policy says is narrow, which is what a change for Elements has to preserve.
if printf '%s\n' "$home" | grep -qi "^content-security-policy:.*frame-ancestors 'none'"; then
    pass "the policy still forbids being framed"
else
    fail "the policy still forbids being framed" "frame-ancestors 'none' is not in the policy"
fi

if printf '%s\n' "$home" | grep -qi "^content-security-policy:.*default-src 'self'"; then
    pass "the policy still defaults to this origin"
else
    fail "the policy still defaults to this origin" "default-src 'self' is not in the policy"
fi

# The operator endpoints. Refused without the key, answered with it. Both checks are guarded on the
# customer page answering 200: against anything else that answers 404 to every path - a proxy with no
# route to the app, a bare web server - the refusal below would pass for the wrong reason.
if [ "$code" != "200" ]; then
    fail "/metrics without the operator key" "the customer page did not answer 200, so a 404 here would prove nothing"
else
    if [ "$(status_of "$BASE/metrics")" = "404" ]; then
        pass "/metrics is 404 without the operator key"
    else
        fail "/metrics is 404 without the operator key" "got $(status_of "$BASE/metrics"); it is either public or refusing with a status that advertises it"
    fi
fi

if [ -n "${RMA_OPERATIONS_KEY:-}" ]; then
    if [ "$(status_of "$BASE/metrics" -H "X-Rag-Admin-Key: $RMA_OPERATIONS_KEY")" = "200" ]; then
        pass "/metrics is 200 with the operator key"
    else
        fail "/metrics is 200 with the operator key" "got a refusal; the key in the environment is not the host's"
    fi
else
    fail "/metrics with the operator key" "RMA_OPERATIONS_KEY is not set, so this check did not run; it must not pass by being skipped"
fi

# An unsigned webhook is refused before any payment code runs. A 200 here would mean the signature check
# is gone, and every later check of the payment path would be about a host that takes anyone's word.
if [ "$code" != "200" ]; then
    fail "an unsigned payment webhook is refused" "the customer page did not answer 200, so the status here would prove nothing"
else
    webhook=$(status_of "$BASE/payments/stripe/webhook" -X POST -H 'Content-Type: application/json' -d '{}')

    case "$webhook" in
        400|401|403) pass "an unsigned payment webhook is refused ($webhook)" ;;
        *) fail "an unsigned payment webhook is refused" "got $webhook" ;;
    esac
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d check(s) failed\n' "$failures" >&2
    exit 1
fi

printf '\nthe front door answers, carries its headers, and refuses what it should\n'
