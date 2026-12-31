#!/usr/bin/env bash
#
# Writes the Prometheus scrape configuration the monitoring host loads, from the template in deploy/.
#
# The template holds one placeholder, `${RMA_WEB_HOST}`, because the scrape target is the Web host's
# public name: the proxy's certificate is issued for it, and an address would fail the certificate
# check on a deployment that is working. Prometheus does not read environment variables, so the
# substitution happens here rather than in the file.
#
# The refusals match the alert receiver renderer: an empty value renders a configuration that
# scrapes nothing, and a published example host belongs to whoever registered the name.
#
# Usage:
#   RMA_WEB_HOST=returns.internal.net scripts/render-prometheus-config.sh [path]
#
# The path defaults to artifacts/prometheus.yml. The rendered file is not committed. Print the path
# and the host, never a key.
#
# Requirements: bash. `scripts/verify-alerts.sh` renders with a synthetic hostname and checks the
# result with promtool, so the template cannot stop parsing without a job going red.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
TEMPLATE="$REPO_ROOT/deploy/prometheus/prometheus.yml.tmpl"
PLACEHOLDER='${RMA_WEB_HOST}'

fail() {
    printf 'FAIL  render-prometheus-config\n        %s\n' "$1" >&2
    exit 1
}

[ -f "$TEMPLATE" ] || fail "$TEMPLATE is missing; nothing to render."

host=${RMA_WEB_HOST:-}

if [ -z "$host" ]; then
    fail "RMA_WEB_HOST is empty. The scrape target would have no host; set it from prod.env."
fi

lower=${host,,}
case "$lower" in
    localhost|*.localhost|*.example|*.example.*|example.com|*.example.com|*.example.org|*.example.net|*.example.test|*.test|*.invalid|*replace-me*|*placeholder*)
        fail "RMA_WEB_HOST names a published example or a local name ('$host'). Use the real host."
        ;;
esac

if ! [[ "$host" =~ ^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$ ]]; then
    fail "RMA_WEB_HOST is not a DNS host name ('$host')."
fi

out=${1:-"$REPO_ROOT/artifacts/prometheus.yml"}
mkdir -p "$(dirname "$out")"

# Parameter expansion rather than sed: a host may hold `.` and `/`, which mean something to sed.
content=$(<"$TEMPLATE")
content=${content//"$PLACEHOLDER"/$host}

printf '%s' "$content" | tr -d '\r' >"$out"

if grep -qF "$PLACEHOLDER" "$out"; then
    fail "the rendered file still holds $PLACEHOLDER; the substitution did not happen."
fi

printf 'rendered %s for %s\n' "$out" "$host"
