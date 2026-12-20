#!/usr/bin/env bash
#
# Local proofs an owner can run before supplying real accounts:
#   - the committed Caddyfile serves both front doors over HTTPS with test certificates
#     (scripts/verify-proxy.sh);
#   - a local webhook receiver answers 200 to a locally signed Stripe event
#     (scripts/fake-stripe-webhook.sh);
#   - corpus signing on a temporary copy through the Compose migrate service (scripts/corpus-sign.sh);
#   - the key-rotation rehearsal on a throwaway local pack (scripts/rehearse-key-rotation.sh);
#   - optionally the full production pack release/rollback rehearsal and the restore drill.
#
# Usage:
#   scripts/local-owner-drill.sh
#   scripts/local-owner-drill.sh --skip-pack --skip-restore
#   scripts/local-owner-drill.sh --skip-pack --skip-restore --skip-corpus
#
# Requirements: docker with the compose plugin, curl, bash. No owner domain, account or credential.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

RUN_PACK=1
RUN_RESTORE=1
RUN_CORPUS=1
while [ "$#" -gt 0 ]; do
    case "$1" in
        --skip-pack) RUN_PACK=0; shift ;;
        --skip-restore) RUN_RESTORE=0; shift ;;
        --skip-corpus) RUN_CORPUS=0; shift ;;
        -h|--help) sed -n '2,/^$/p' "$0"; exit 0 ;;
        *) echo "local-owner-drill: unknown option $1" >&2; exit 2 ;;
    esac
done

command -v docker >/dev/null 2>&1 || { echo "local-owner-drill: docker is required" >&2; exit 2; }
command -v bash >/dev/null 2>&1 || { echo "local-owner-drill: bash is required" >&2; exit 2; }

hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

dockerpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi
}

CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}
RECEIVER="rma-local-webhook-$$"
PORT=18080
CORPUS_PROJECT="rma-local-corpus-$$"
CORPUS_ENV=""
WORK=$(mktemp -d)

cleanup_corpus() {
    if [ -n "$CORPUS_ENV" ] && [ -f "$CORPUS_ENV" ]; then
        MSYS_NO_PATHCONV=1 docker compose -p "$CORPUS_PROJECT" \
            -f "$(dockerpath "$REPO_ROOT/docker-compose.prod.yml")" \
            --env-file "$(dockerpath "$CORPUS_ENV")" \
            down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    docker image rm "${CORPUS_PROJECT}-migrate:latest" >/dev/null 2>&1 || true
    CORPUS_ENV=""
}

cleanup() {
    docker rm -f "$RECEIVER" >/dev/null 2>&1 || true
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
    respond "ok" 200
}
EOF

MSYS_NO_PATHCONV=1 docker run -d --name "$RECEIVER" -p "127.0.0.1:$PORT:8080" \
    -v "$(hostpath "$WORK"):/etc/caddy:ro" "$CADDY_IMAGE" \
    caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null

receiver_ready=0
for _ in $(seq 1 20); do
    if curl -fsS "http://127.0.0.1:$PORT/" >/dev/null 2>&1; then
        receiver_ready=1
        break
    fi
    sleep 0.5
done
if [ "$receiver_ready" != 1 ]; then
    echo "local-owner-drill: the local receiver did not start" >&2
    docker logs "$RECEIVER" 2>&1 | tail -12 >&2 || true
    exit 1
fi
printf 'ok    local webhook receiver answers on 127.0.0.1:%s\n' "$PORT"

./scripts/fake-stripe-webhook.sh \
    --url "http://127.0.0.1:$PORT/payments/stripe/webhook" \
    --secret "whsec_local_drill_secret" \
    --event-id "evt_local_drill_$$"
printf 'ok    locally signed Stripe event reached the local receiver\n'

if [ "$RUN_CORPUS" = 1 ]; then
    printf '\n== local owner drill: corpus signing through Compose\n'
    CORPUS_ENV="$WORK/corpus-prod.env"
    cat >"$CORPUS_ENV" <<'EOF'
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=local-drill-db-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.local-drill.invalid
RMA_MCP_HOST=mcp.local-drill.invalid
ACME_EMAIL=ops@local-drill.invalid
RMA_OPERATIONS_KEY=local-drill-operator-key
OIDC_AUTHORITY=https://idp.local-drill.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=local-drill-oidc-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_test_local_drill_key
STRIPE_WEBHOOK_SECRET=whsec_local_drill_key
RAG_ADMIN_KEY=local-drill-rag-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.local-drill.invalid/v1
EOF
    audit_key=$(printf 'local-drill-audit-hash-key-012345' | base64 | tr -d '\n')
    printf 'MCP_AUDIT_HASH_KEY=%s\n' "$audit_key" >>"$CORPUS_ENV"

    cp -R "$REPO_ROOT/knowledge-base" "$WORK/knowledge-base"
    if ! MSYS_NO_PATHCONV=1 docker compose -p "$CORPUS_PROJECT" \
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
    printf 'ok    corpus signing through Compose signed 19 article(s) in a temporary copy\n'
    cleanup_corpus
fi

printf '\n== local owner drill: key rotation rehearsal\n'
./scripts/rehearse-key-rotation.sh

if [ "$RUN_PACK" = 1 ]; then
    printf '\n== local owner drill: full production pack release rehearsal\n'
    ./scripts/release-rehearsal.sh
fi

if [ "$RUN_RESTORE" = 1 ]; then
    printf '\n== local owner drill: restore drill\n'
    ./scripts/with-age.sh ./scripts/restore-drill.sh
fi

printf '\nall requested local owner drill checks passed\n'
