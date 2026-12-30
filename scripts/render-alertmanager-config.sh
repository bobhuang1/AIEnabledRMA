#!/usr/bin/env bash
#
# Writes the Alertmanager configuration the monitoring host loads, from the template in deploy/.
#
# The template holds one placeholder, `${RMA_ALERT_WEBHOOK_URL}`, because the only value that differs
# per deployment is where the alerts go. Alertmanager does not read environment variables, so the
# substitution happens here rather than in the file: a committed URL would send one deployment's
# alerts to another's endpoint, and a URL pasted by hand is the copy nobody checks.
#
# The two refusals are the point of the script. An empty value renders a configuration Alertmanager
# accepts and every alert is then dropped, which reads exactly like a deployment with nothing to
# report; and the example host is published in this repository, so a deployment that kept it would
# post its alerts to an address anyone can register. Both stop here instead.
#
# Usage:
#   RMA_ALERT_WEBHOOK_URL=https://alerts.internal.example/rma scripts/render-alertmanager-config.sh [path]
#
# The path defaults to artifacts/alertmanager.yml. The rendered file is not committed: it carries a
# deployment's own address. Print the path, never the URL: it is a receiver's credential in some
# services, and a shell history is a file.
#
# Requirements: bash. `scripts/verify-alerts.sh` renders with a synthetic URL and checks the result
# with amtool, so the template cannot stop parsing without a job going red.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
TEMPLATE="$REPO_ROOT/deploy/prometheus/alertmanager.yml.tmpl"
PLACEHOLDER='${RMA_ALERT_WEBHOOK_URL}'

# One owner for the URL rules: alert_url_allowed and alert_url_host are the same checks
# scripts/alert-webhook.sh and scripts/nightly-alert.sh use, so the three senders cannot drift.
# shellcheck source=scripts/alert-payload-lib.sh
. "$REPO_ROOT/scripts/alert-payload-lib.sh"

fail() {
    printf 'FAIL  render-alertmanager-config\n        %s\n' "$1" >&2
    exit 1
}

[ -f "$TEMPLATE" ] || fail "$TEMPLATE is missing; nothing to render."

url=${RMA_ALERT_WEBHOOK_URL:-}

if [ -z "$url" ]; then
    fail "RMA_ALERT_WEBHOOK_URL is empty. An empty receiver drops every alert, so the file is not written."
fi

case "$url" in
    https://*) ;;
    *) fail "RMA_ALERT_WEBHOOK_URL must start with https://, and it is '$url'." ;;
esac

url_host=$(alert_url_host "$url")
[ -n "$url_host" ] || fail "RMA_ALERT_WEBHOOK_URL has no host: '$url'."

# The hosts in deploy/prod.env.example are published in this repository (RFC 2606), so an alert sent
# to one of them reaches whoever registered the name, not the operator. alert_url_allowed owns that
# list and also refuses a non-https URL, including a loopback http URL; the host value must be https.
if ! alert_url_allowed "$url"; then
    fail "RMA_ALERT_WEBHOOK_URL names a published example ('$url'). Use the receiver's real address."
fi

host=$url_host

out=${1:-"$REPO_ROOT/artifacts/alertmanager.yml"}
mkdir -p "$(dirname "$out")"

# Parameter expansion rather than sed: a URL may hold `&`, `/` and `.`, and each of them means
# something to sed's replacement.
content=$(<"$TEMPLATE")
content=${content//"$PLACEHOLDER"/$url}

printf '%s' "$content" | tr -d '\r' >"$out"

if grep -qF "$PLACEHOLDER" "$out"; then
    fail "the rendered file still holds $PLACEHOLDER; the substitution did not happen."
fi

printf 'rendered %s for %s\n' "$out" "$host"
