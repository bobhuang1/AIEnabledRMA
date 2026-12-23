#!/usr/bin/env bash
#
# Send a systemd unit failure to the same Alertmanager webhook receiver the Prometheus alerts use.
# `deploy/rma-alert@.service` is started by `OnFailure=rma-alert@%n.service` from the backup and
# backup-freshness units, so a failed backup or a stale off-host copy reaches a person without
# waiting for a dashboard nobody has open.
#
# Usage:
#   scripts/alert-webhook.sh rma-backup.service
#   scripts/alert-webhook.sh rma-backup-freshness.service
#
# Environment:
#   RMA_ALERT_WEBHOOK_URL  required. The same receiver URL `render-alertmanager-config.sh` uses.
#
# The payload is the Alertmanager webhook shape, so a receiver built for Alertmanager needs no
# second parser. It never prints the URL: the URL can be a credential.

set -euo pipefail

unit=${1:-}
[ -n "$unit" ] || { echo "alert-webhook: usage: $0 <failed-unit>" >&2; exit 2; }

url=${RMA_ALERT_WEBHOOK_URL:-}
if [ -z "$url" ]; then
    echo "alert-webhook: RMA_ALERT_WEBHOOK_URL is not set; cannot send the ${unit} alert." >&2
    echo "              Put it in /etc/aienabledrma/alert.env for rma-alert@.service." >&2
    exit 2
fi

case "$url" in
    https://*) ;;
    http://127.0.0.1:*|http://localhost:*) ;;
    *) echo "alert-webhook: RMA_ALERT_WEBHOOK_URL must start with https://." >&2; exit 2 ;;
esac

url_host=${url#*://}
url_host=${url_host%%/*}
url_host=${url_host#*@}
url_host=${url_host%%:*}
lower_host=${url_host,,}
case "$lower_host" in
    example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|example.invalid|*.example.invalid|*.example|*rehearsal.invalid|*replace-me*|*replace-with-*|*placeholder*)
        echo "alert-webhook: RMA_ALERT_WEBHOOK_URL names a published example host; refusing." >&2
        exit 2
        ;;
esac

host=${HOSTNAME:-unknown host}

case "$unit" in
    rma-backup.service)
        alertname=RmaBackupFailed
        severity=critical
        summary="The nightly RMA database backup failed on ${host}"
        description="scripts/backup.sh did not finish. Read the journal with journalctl -u rma-backup.service and follow '3. Restore the database' in docs/operations.md."
        ;;
    rma-backup-freshness.service)
        alertname=RmaBackupStale
        severity=critical
        summary="The off-host RMA database backup is stale on ${host}"
        description="No backup newer than the allowed age was found at BACKUP_REMOTE, or the check could not list it. Read '3. Restore the database' and 'Database backups' in docs/operations.md, and check journalctl -u rma-backup-freshness.service."
        ;;
    *)
        alertname=RmaUnitFailed
        severity=warning
        summary="The RMA unit ${unit} failed on ${host}"
        description="Read journalctl -u ${unit} on the host and follow docs/operations.md."
        ;;
esac

json_escape() {
    printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g' -e 's/\r/ /g' -e 's/\n/ /g' -e 's/\t/ /g'
}

started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
summary_json=$(json_escape "$summary")
description_json=$(json_escape "$description")
host=$(json_escape "$host")
alertname_json=$(json_escape "$alertname")
unit_json=$(json_escape "$unit")
severity_json=$(json_escape "$severity")

payload=$(printf '{"version":"4","groupKey":"{}:{alertname=\\"%s\\"}","status":"firing","receiver":"operator","groupLabels":{"alertname":"%s"},"commonLabels":{"alertname":"%s","severity":"%s","service":"%s"},"commonAnnotations":{"summary":"%s","description":"%s"},"externalURL":"","alerts":[{"status":"firing","labels":{"alertname":"%s","severity":"%s","service":"%s","host":"%s"},"annotations":{"summary":"%s","description":"%s"},"startsAt":"%s","endsAt":"0001-01-01T00:00:00Z","generatorURL":"","fingerprint":"%s"}]}' \
    "$alertname_json" "$alertname_json" "$alertname_json" "$severity_json" "$unit_json" \
    "$summary_json" "$description_json" "$alertname_json" "$severity_json" "$unit_json" "$host" \
    "$summary_json" "$description_json" "$started" "$unit_json")

command -v curl >/dev/null 2>&1 || { echo "alert-webhook: curl is required" >&2; exit 2; }

printf '%s' "$payload" | curl -fsSL -X POST \
    -H 'Content-Type: application/json' \
    --data-binary @- \
    "$url" >/dev/null

echo "alert-webhook: sent ${alertname} for ${unit}"
