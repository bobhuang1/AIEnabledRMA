#!/usr/bin/env bash
#
# Shared Alertmanager webhook helpers for `scripts/alert-webhook.sh` (host units),
# `scripts/nightly-alert.sh` (GitHub workflow alerts) and `scripts/render-alertmanager-config.sh`
# (the Alertmanager receiver address). One owner for the wire shape, the URL rules and the
# fingerprint, so the senders cannot drift apart.
#
# Source this file; it defines functions only and runs no command.

# Host part of a URL, without scheme, path, user info or port.
alert_url_host() {
    local url=$1 host
    host=${url#*://}
    host=${host%%/*}
    host=${host#*@}
    host=${host%%:*}
    printf '%s' "$host"
}

# Print why alert_url_allowed refuses the URL, or nothing when it allows it. One owner for the
# reason, so a caller's message cannot name a rule the URL did not break.
alert_url_refusal_reason() {
    local url=$1 host lower
    case "$url" in
        https://*) ;;
        http://127.0.0.1:*|http://localhost:*)
            [ "${RMA_ALERT_ALLOW_LOOPBACK_HTTP:-0}" = "1" ] || { printf 'not an https URL'; return; }
            ;;
        *) printf 'not an https URL'; return ;;
    esac
    host=$(alert_url_host "$url")
    [ -n "$host" ] || { printf 'a URL with no host'; return; }
    lower=${host,,}
    case "$lower" in
        *replace-me*|*replace-with-*|*placeholder*)
            printf 'a placeholder host'
            ;;
        example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|example.invalid|*.example.invalid|example|*.example)
            printf 'an example host'
            ;;
        *rehearsal.invalid)
            printf 'a rehearsal host'
            ;;
    esac
}

# True when the URL is an https URL (or a loopback http URL when the tests set
# RMA_ALERT_ALLOW_LOOPBACK_HTTP=1) and does not name a published example host, a placeholder or a
# rehearsal host. A host-side value must be https: the loopback form exists only so the script
# tests can post to their local receiver.
alert_url_allowed() {
    [ -z "$(alert_url_refusal_reason "$1")" ]
}

alert_json_escape() {
    local value=$1
    # A summary or description can span lines; JSON strings cannot. Flatten every line break
    # and tab to a space before escaping the backslash and the quote.
    value=${value//$'\r'/ }
    value=${value//$'\n'/ }
    value=${value//$'\t'/ }
    printf '%s' "$value" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'
}

# Prints one Alertmanager webhook payload (version 4). The fingerprint is taken from the seed, so
# two alerts with different titles have different fingerprints and a firing/resolved pair for one
# title shares one. The URL is never passed here, so the payload cannot carry a credential.
alert_payload_json() {
    local status=$1 alertname=$2 severity=$3 service=$4 host=$5 seed=$6 summary=$7 description=$8
    local fingerprint started ends
    command -v sha256sum >/dev/null 2>&1 || return 1
    fingerprint=$(printf '%s' "$seed" | sha256sum | cut -c1-16)
    started="0001-01-01T00:00:00Z"
    ends="0001-01-01T00:00:00Z"
    if [ "$status" = "firing" ]; then
        started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
    else
        ends=$(date -u +%Y-%m-%dT%H:%M:%SZ)
    fi

    alertname=$(alert_json_escape "$alertname")
    severity=$(alert_json_escape "$severity")
    service=$(alert_json_escape "$service")
    host=$(alert_json_escape "$host")
    summary=$(alert_json_escape "$summary")
    description=$(alert_json_escape "$description")

    printf '{"version":"4","groupKey":"{}:{alertname=\\"%s\\"}","status":"%s","receiver":"operator","groupLabels":{"alertname":"%s"},"commonLabels":{"alertname":"%s","severity":"%s","service":"%s"},"commonAnnotations":{"summary":"%s","description":"%s"},"externalURL":"","alerts":[{"status":"%s","labels":{"alertname":"%s","severity":"%s","service":"%s","host":"%s"},"annotations":{"summary":"%s","description":"%s"},"startsAt":"%s","endsAt":"%s","generatorURL":"","fingerprint":"%s"}]}' \
        "$alertname" "$status" "$alertname" "$alertname" "$severity" "$service" \
        "$summary" "$description" \
        "$status" "$alertname" "$severity" "$service" "$host" \
        "$summary" "$description" "$started" "$ends" "$fingerprint"
}

# Posts one payload to the receiver. Prints nothing; the caller decides whether a failure is fatal.
alert_post_webhook() {
    local url=$1 payload=$2 max_time=${3:-15}
    command -v curl >/dev/null 2>&1 || return 2
    printf '%s' "$payload" | curl -fsSL --max-time "$max_time" -X POST \
        -H 'Content-Type: application/json' --data-binary @- "$url" >/dev/null
}
