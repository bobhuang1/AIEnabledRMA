#!/usr/bin/env bash
#
# Local proofs an owner can run before supplying real accounts:
#   - the committed Caddyfile serves both front doors over HTTPS with test certificates
#     (scripts/verify-proxy.sh);
#   - a local webhook receiver answers 200 to a locally signed Stripe event
#     (scripts/fake-stripe-webhook.sh);
#   - the same receiver logs the systemd failure alert that scripts/alert-webhook.sh posts
#     (scripts/alert-webhook.sh);
#   - corpus signing on a temporary copy through the Compose migrate service (scripts/corpus-sign.sh);
#   - the key-rotation rehearsal on a throwaway local pack (scripts/rehearse-key-rotation.sh);
#   - the local registry rehearsal with a key rotation on the pulled-image pack
#     (scripts/rehearse-local-registry.sh), the fake Dataverse rehearsal (scripts/rehearse-dataverse.sh)
#     and the fake Stripe API rehearsal (scripts/rehearse-stripe-api.sh);
#   - optionally the full production pack release/rollback rehearsal and the restore drill.
#
# On success it prints a ready progress.md entry whose heading holds the date and "local owner
# drill passed"; scripts/handover-status.sh then shows the drill as passed.
#
# Usage:
#   scripts/local-owner-drill.sh
#   scripts/local-owner-drill.sh --skip-pack --skip-restore
#   scripts/local-owner-drill.sh --skip-pack --skip-restore --skip-corpus --skip-extra
#
# Requirements: docker with the compose plugin, curl, bash. No owner domain, account or credential.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

RUN_PACK=1
RUN_RESTORE=1
RUN_CORPUS=1
RUN_EXTRA=1
while [ "$#" -gt 0 ]; do
    case "$1" in
        --skip-pack) RUN_PACK=0; shift ;;
        --skip-restore) RUN_RESTORE=0; shift ;;
        --skip-corpus) RUN_CORPUS=0; shift ;;
        --skip-extra) RUN_EXTRA=0; shift ;;
        -h|--help) sed -n '2,/^$/p' "$0"; exit 0 ;;
        *) echo "local-owner-drill: unknown option $1" >&2; exit 2 ;;
    esac
done

. "$REPO_ROOT/scripts/rehearsal-lib.sh"
rehearsal_check_tools local-owner-drill

CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}
RECEIVER="rma-local-webhook-$$"
PORT=18080
CORPUS_PROJECT="rma-local-corpus-$$"
CORPUS_ENV=""
WORK=$(mktemp -d)

cleanup_corpus() {
    if [ -n "$CORPUS_ENV" ] && [ -f "$CORPUS_ENV" ]; then
        MSYS_NO_PATHCONV=1 "$REAL_DOCKER" compose -p "$CORPUS_PROJECT" \
            -f "$(dockerpath "$REPO_ROOT/docker-compose.prod.yml")" \
            --env-file "$(dockerpath "$CORPUS_ENV")" \
            down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    "$REAL_DOCKER" image rm "${CORPUS_PROJECT}-migrate:latest" >/dev/null 2>&1 || true
    CORPUS_ENV=""
}

cleanup() {
    "$REAL_DOCKER" rm -f "$RECEIVER" >/dev/null 2>&1 || true
    cleanup_corpus
    rm -rf "$WORK" 2>/dev/null || true
}
trap cleanup EXIT

printf '\n== local owner drill: test certificates and proxy\n'
./scripts/verify-proxy.sh

printf '\n== local owner drill: local webhook receiver and signed Stripe event\n'
cat >"$WORK/Caddyfile" <<'EOF'
{
    admin off
    auto_https off
}
:8080 {
    log {
        output stderr
        format json
    }
    respond "ok" 200
}
EOF

MSYS_NO_PATHCONV=1 "$REAL_DOCKER" run -d --name "$RECEIVER" -p "127.0.0.1:$PORT:8080" \
    -v "$(hostpath "$WORK"):/etc/caddy:ro" "$CADDY_IMAGE" \
    caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null

if ! rehearsal_wait_for_http "http://127.0.0.1:$PORT/" 20; then
    echo "local-owner-drill: the local receiver did not start" >&2
    "$REAL_DOCKER" logs "$RECEIVER" 2>&1 | tail -12 >&2 || true
    exit 1
fi
pass "local webhook receiver answers on 127.0.0.1:$PORT"

STRIPE_WEBHOOK_SECRET="whsec_local_drill_secret" ./scripts/fake-stripe-webhook.sh \
    --url "http://127.0.0.1:$PORT/payments/stripe/webhook" \
    --event-id "evt_local_drill_$$"
pass "locally signed Stripe event reached the local receiver"

printf '\n== local owner drill: local alert webhook route\n'
if ! RMA_ALERT_WEBHOOK_URL="http://127.0.0.1:$PORT/alerts/rma" \
    ./scripts/alert-webhook.sh rma-backup.service >"$WORK/alert-webhook.log" 2>&1; then
    echo "local-owner-drill: alert-webhook.sh failed" >&2
    tail -12 "$WORK/alert-webhook.log" >&2 || true
    exit 1
fi
if ! grep -q "alert-webhook: sent RmaBackupFailed for rma-backup.service" "$WORK/alert-webhook.log"; then
    echo "local-owner-drill: alert-webhook.sh did not report the sent alert" >&2
    tail -12 "$WORK/alert-webhook.log" >&2 || true
    exit 1
fi
alert_delivered=0
for _ in $(seq 1 20); do
    if "$REAL_DOCKER" logs "$RECEIVER" 2>&1 | grep -q '"uri":"/alerts/rma"'; then
        alert_delivered=1
        break
    fi
    sleep 0.25
done
if [ "$alert_delivered" = 1 ]; then
    pass "the local receiver logged the alert webhook POST to /alerts/rma"
else
    echo "local-owner-drill: the local receiver did not log the alert webhook request" >&2
    "$REAL_DOCKER" logs "$RECEIVER" 2>&1 | tail -12 >&2 || true
    exit 1
fi

if [ "$RUN_CORPUS" = 1 ]; then
    printf '\n== local owner drill: corpus signing through Compose\n'
    CORPUS_ENV="$WORK/corpus-prod.env"
    rehearsal_write_env local-drill "$CORPUS_ENV"
    audit_key=$(printf 'local-drill-audit-hash-key-012345' | base64 | tr -d '\n')
    printf 'MCP_AUDIT_HASH_KEY=%s\n' "$audit_key" >>"$CORPUS_ENV"

    cp -R "$REPO_ROOT/knowledge-base" "$WORK/knowledge-base"
    if ! MSYS_NO_PATHCONV=1 "$REAL_DOCKER" compose -p "$CORPUS_PROJECT" \
        -f "$(dockerpath "$REPO_ROOT/docker-compose.prod.yml")" \
        --env-file "$(dockerpath "$CORPUS_ENV")" \
        --profile ops build migrate >"$WORK/corpus-build.log" 2>&1; then
        echo "local-owner-drill: the migrate image build failed" >&2
        tail -12 "$WORK/corpus-build.log" >&2 || true
        exit 1
    fi

    if ! COMPOSE_PROJECT_NAME="$CORPUS_PROJECT" COMPOSE_FILE=docker-compose.prod.yml \
        ./scripts/corpus-sign.sh \
        --env-file "$CORPUS_ENV" \
        --path "$WORK/knowledge-base" \
        --by "Local Owner Drill Reviewer" \
        --date 2026-12-20 --next-review 2027-12-20 --apply >"$WORK/corpus-sign.log" 2>&1; then
        echo "local-owner-drill: corpus signing failed" >&2
        tail -12 "$WORK/corpus-sign.log" >&2 || true
        exit 1
    fi

    if ! CORPUS_ROOT="$WORK/knowledge-base" ./scripts/corpus-review.sh >"$WORK/corpus-review.log" 2>&1; then
        echo "local-owner-drill: the signed temporary corpus did not verify" >&2
        tail -12 "$WORK/corpus-review.log" >&2 || true
        exit 1
    fi

    if ! grep -q "Signed 19 article(s)" "$WORK/corpus-sign.log"; then
        echo "local-owner-drill: corpus signing did not report the 19 articles" >&2
        tail -12 "$WORK/corpus-sign.log" >&2 || true
        exit 1
    fi
    pass "corpus signing through Compose signed 19 article(s) in a temporary copy"
    cleanup_corpus
fi

printf '\n== local owner drill: key rotation rehearsal\n'
./scripts/rehearse-key-rotation.sh

if [ "$RUN_EXTRA" = 1 ]; then
    printf '\n== local owner drill: local registry rehearsal\n'
    ./scripts/rehearse-local-registry.sh
    printf '\n== local owner drill: fake Dataverse rehearsal\n'
    ./scripts/rehearse-dataverse.sh
    printf '\n== local owner drill: fake Stripe API rehearsal\n'
    ./scripts/rehearse-stripe-api.sh
fi

if [ "$RUN_PACK" = 1 ]; then
    printf '\n== local owner drill: full production pack release rehearsal\n'
    ./scripts/release-rehearsal.sh
fi

if [ "$RUN_RESTORE" = 1 ]; then
    printf '\n== local owner drill: restore drill\n'
    ./scripts/with-age.sh ./scripts/restore-drill.sh
fi

printf '\nall requested local owner drill checks passed\n'
printf '\nRecord this pass in progress.md:\n\n'
printf '### %s (local owner drill passed)\n\n' "$(date -u +%F)"
printf -- '- `scripts/local-owner-drill.sh` passed: all requested local owner drill checks passed.\n'
printf -- '- `scripts/verify-proxy.sh` passed in the local owner drill.\n'
if [ "$RUN_CORPUS" = 1 ]; then
    printf -- '- `scripts/corpus-sign.sh` passed in the local owner drill.\n'
fi
printf -- '- `scripts/rehearse-key-rotation.sh` passed in the local owner drill.\n'
if [ "$RUN_EXTRA" = 1 ]; then
    printf -- '- `scripts/rehearse-local-registry.sh` passed in the local owner drill.\n'
    printf -- '- `scripts/rehearse-dataverse.sh` passed in the local owner drill.\n'
    printf -- '- `scripts/rehearse-stripe-api.sh` passed in the local owner drill.\n'
fi
if [ "$RUN_PACK" = 1 ]; then
    printf -- '- `scripts/release-rehearsal.sh` passed in the local owner drill.\n'
fi
if [ "$RUN_RESTORE" = 1 ]; then
    printf -- '- `scripts/restore-drill.sh` passed in the local owner drill.\n'
fi
