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
# The payload is the Alertmanager webhook shape built by `scripts/alert-payload-lib.sh`, the same
# builder the nightly GitHub alert uses. It never prints the URL: the URL can be a credential.

set -euo pipefail

unit=${1:-}
[ -n "$unit" ] || { echo "alert-webhook: usage: $0 <failed-unit>" >&2; exit 2; }

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# shellcheck source=scripts/alert-payload-lib.sh
. "$REPO_ROOT/scripts/alert-payload-lib.sh"

url=${RMA_ALERT_WEBHOOK_URL:-}
if [ -z "$url" ]; then
    echo "alert-webhook: RMA_ALERT_WEBHOOK_URL is not set; cannot send the ${unit} alert." >&2
    echo "              Put it in /etc/aienabledrma/alert.env for rma-alert@.service." >&2
    exit 2
fi

case "$url" in
    https://*) ;;
    http://127.0.0.1:*|http://localhost:*)
        # Loopback http exists for the script tests only; a host value must be https.
        [ "${RMA_ALERT_ALLOW_LOOPBACK_HTTP:-0}" = "1" ] || {
            echo "alert-webhook: RMA_ALERT_WEBHOOK_URL must start with https://." >&2
            exit 2
        }
        ;;
    *) echo "alert-webhook: RMA_ALERT_WEBHOOK_URL must start with https://." >&2; exit 2 ;;
esac

if ! alert_url_allowed "$url"; then
    echo "alert-webhook: RMA_ALERT_WEBHOOK_URL names a published example host; refusing." >&2
    exit 2
fi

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

command -v curl >/dev/null 2>&1 || { echo "alert-webhook: curl is required" >&2; exit 2; }
command -v sha256sum >/dev/null 2>&1 || { echo "alert-webhook: sha256sum is required" >&2; exit 2; }

payload=$(alert_payload_json firing "$alertname" "$severity" "$unit" "$host" \
    "${alertname}:${unit}" "$summary" "$description")

alert_post_webhook "$url" "$payload"

echo "alert-webhook: sent ${alertname} for ${unit}"
