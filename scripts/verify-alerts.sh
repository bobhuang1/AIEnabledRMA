#!/usr/bin/env bash
#
# Checks the scrape configuration, then runs the alert rules against made-up series.
#
# `promtool check config` answers what a YAML parser cannot: that every file the configuration names
# is there and every expression parses. It does not answer whether a rule fires. A selector for a
# label value nobody emits, a threshold nothing crosses and a `for:` longer than the alert has time
# to hold all pass that check, and each of them reads as a deployment with nothing to report.
# `promtool test rules` answers it, against the series in deploy/prometheus/rules_test.yml: every
# rule has one case that must fire and one that must stay quiet.
#
# Usage:
#   scripts/verify-alerts.sh
#
# Environment:
#   PROMETHEUS_IMAGE  the tool image, pinned by tag and digest (see the default below)
#
# Requirements: docker. It starts no server and publishes no port.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROMETHEUS_IMAGE=${PROMETHEUS_IMAGE:-prom/prometheus:v2.55.1@sha256:2659f4c2ebb718e7695cb9b25ffa7d6be64db013daba13e05c875451cf51b0d3}

command -v docker >/dev/null 2>&1 || { echo "verify-alerts: docker is required" >&2; exit 2; }

# docker.exe reads host paths rather than the shell's /c/... form, and the rules are mounted into
# the container. On Linux the conversion is inert.
hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

promtool() {
    MSYS2_ARG_CONV_EXCL='*' docker run --rm \
        -v "$(hostpath "$PWD/deploy/prometheus"):/etc/prometheus:ro" \
        --entrypoint /bin/promtool "$PROMETHEUS_IMAGE" "$@"
}

promtool check config /etc/prometheus/prometheus.yml
promtool test rules /etc/prometheus/rules_test.yml

printf '\nalerts: the configuration resolves and every rule fires on the series it names\n'
