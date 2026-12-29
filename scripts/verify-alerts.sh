#!/usr/bin/env bash
#
# Checks the scrape configuration, then runs the alert rules against made-up series, then checks the
# Alertmanager configuration the rules' alerts are routed to.
#
# `promtool check config` answers what a YAML parser cannot: that every file the configuration names
# is there and every expression parses. It does not answer whether a rule fires. A selector for a
# label value nobody emits, a threshold nothing crosses and a `for:` longer than the alert has time
# to hold all pass that check, and each of them reads as a deployment with nothing to report.
# `promtool test rules` answers it, against the series in deploy/prometheus/rules_test.yml: every
# rule has one case that must fire and one that must stay quiet.
#
# A rule that fires is still a red row on a page nobody has open until an Alertmanager receives it,
# so the routing checks are the rest of the script: the template renders with a synthetic receiver,
# `amtool check-config` accepts what it renders, the two outbox alerts route to the operator
# receiver, and the renderer refuses the two values that would make the file look configured while
# dropping every alert - an empty URL and a published example.
#
# Usage:
#   scripts/verify-alerts.sh
#
# Environment:
#   PROMETHEUS_IMAGE   the tool image, pinned by tag and digest (see the default below)
#   ALERTMANAGER_IMAGE the image that carries amtool, pinned the same way
#
# Requirements: docker. It starts no server and publishes no port.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROMETHEUS_IMAGE=${PROMETHEUS_IMAGE:-prom/prometheus:v2.55.1@sha256:2659f4c2ebb718e7695cb9b25ffa7d6be64db013daba13e05c875451cf51b0d3}
ALERTMANAGER_IMAGE=${ALERTMANAGER_IMAGE:-prom/alertmanager:v0.28.1@sha256:27c475db5fb156cab31d5c18a4251ac7ed567746a2483ff264516437a39b15ba}

command -v docker >/dev/null 2>&1 || { echo "verify-alerts: docker is required" >&2; exit 2; }

# docker.exe reads host paths rather than the shell's /c/... form, and the files are mounted into the
# containers. On Linux the conversion is inert.
hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

work=$(mktemp -d)
# The prometheus image runs promtool as an unprivileged user, and mktemp makes a 700 directory:
# on a Linux runner the mounted directory is then unreadable and every check fails with a
# permission error. The rendered files hold no secret, so let the container read the directory.
chmod 0755 "$work"
trap 'rm -rf "$work"' EXIT

promtool() {
    MSYS2_ARG_CONV_EXCL='*' docker run --rm \
        -v "$(hostpath "$work"):/etc/prometheus:ro" \
        --entrypoint /bin/promtool "$PROMETHEUS_IMAGE" "$@"
}

amtool() {
    local file=$1
    shift
    MSYS2_ARG_CONV_EXCL='*' docker run --rm \
        -v "$(hostpath "$file"):/etc/alertmanager/alertmanager.yml:ro" \
        --entrypoint /bin/amtool "$ALERTMANAGER_IMAGE" "$@"
}

# The scrape configuration is a template too: render it with a synthetic host the way a deployment
# does, and check the result and the rules beside it from one mounted directory.
RMA_WEB_HOST="returns.rma-rehearsal.net" \
    bash ./scripts/render-prometheus-config.sh "$work/prometheus.yml" >/dev/null
cp deploy/prometheus/rules.yml deploy/prometheus/rules_test.yml "$work/"

promtool check config /etc/prometheus/prometheus.yml
promtool test rules /etc/prometheus/rules_test.yml

# The scrape renderer refuses an empty host and a published example, for the same reason the alert
# receiver renderer does.
for bad_host in "" "returns.example.com" "returns.example"; do
    if RMA_WEB_HOST="$bad_host" \
        bash ./scripts/render-prometheus-config.sh "$work/bad-prometheus.yml" >/dev/null 2>&1; then
        printf 'FAIL  the scrape renderer accepted RMA_WEB_HOST=%s\n' "$bad_host" >&2
        exit 1
    fi

done

if ! grep -qF '${RMA_WEB_HOST}' deploy/prometheus/prometheus.yml.tmpl; then
    printf 'FAIL  deploy/prometheus/prometheus.yml.tmpl no longer holds ${RMA_WEB_HOST}\n' >&2
    exit 1
fi

# One rendered file, from a synthetic receiver: the template is what is being checked, not an
# operator's address. The address is a `.test` name, which no resolver answers.
rendered="$work/alertmanager.yml"
RMA_ALERT_WEBHOOK_URL="https://alerts.rehearsal.test/rma" \
    bash ./scripts/render-alertmanager-config.sh "$rendered" >/dev/null

amtool "$rendered" check-config /etc/alertmanager/alertmanager.yml

# The two outbox alerts must reach the receiver too: a rule that fires and has no route is silent.
for alert in RmaNotificationOutboxStuck RmaNotificationOutboxFailed; do
    if route=$(amtool "$rendered" config routes test \
        --config.file=/etc/alertmanager/alertmanager.yml \
        alertname="$alert" severity=warning 2>&1) && printf '%s' "$route" | grep -q 'operator'; then
        printf 'ok    %s routes to the operator receiver\n' "$alert"
    else
        printf 'FAIL  %s does not route to the operator receiver: %s\n' "$alert" "$route" >&2
        exit 1
    fi
done

# The first refusal: no receiver at all. Alertmanager accepts an empty URL and sends nothing, which
# is the failure this script exists to catch, so the renderer must not write the file.
if RMA_ALERT_WEBHOOK_URL="" bash ./scripts/render-alertmanager-config.sh "$work/empty.yml" >/dev/null 2>&1; then
    printf 'FAIL  the renderer accepted an empty RMA_ALERT_WEBHOOK_URL\n' >&2
    exit 1
fi

# The second refusal: the example host this repository publishes. A deployment that kept it posts its
# alerts to a name anyone can register.
if RMA_ALERT_WEBHOOK_URL="https://alerts.example.com/rma" \
    bash ./scripts/render-alertmanager-config.sh "$work/example.yml" >/dev/null 2>&1; then
    printf 'FAIL  the renderer accepted a published example host\n' >&2
    exit 1
fi

# And the template has to be what the renderer substitutes into: a file that lost the placeholder
# would render to a literal URL, which is the committed address the template exists to avoid.
if ! grep -qF '${RMA_ALERT_WEBHOOK_URL}' deploy/prometheus/alertmanager.yml.tmpl; then
    printf 'FAIL  deploy/prometheus/alertmanager.yml.tmpl no longer holds ${RMA_ALERT_WEBHOOK_URL}\n' >&2
    exit 1
fi

printf '\nalerts: the configuration resolves, every rule fires on the series it names, and a fired alert has a receiver\n'
