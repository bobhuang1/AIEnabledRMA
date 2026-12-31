#!/usr/bin/env bash
#
# Rehearse key rotation on a throwaway local production pack, with no owner account, domain or
# registry. It uses a synthetic env file and its own compose project name, so it never touches a
# stack already running on the host.
#
# Proves, over the pack's own internal network:
#   1. rotating RMA_OPERATIONS_KEY recreates web; /metrics answers 200 with the new key and 404
#      with the old key;
#   2. rotating POSTGRES_PASSWORD changes the database role, old credentials are refused and the
#      recreated web host still answers /health/ready with 200;
#   3. rotating MCP_AUDIT_HASH_KEY recreates mcp and its /health answers 200. The keyed fingerprint
#      difference itself is covered by AuditHashAndReturnsTests;
#   4. rotating RAG_ADMIN_KEY recreates rag; /diagnostics asked from the web container (the rag image
#      is chiseled and has no shell) answers 200 with the new key and 404 with the old key;
#   5. rotating STRIPE_WEBHOOK_SECRET recreates web; a webhook signed with the new secret answers
#      200 and one signed with the old secret answers 400.
#
# The five values are the ones the runbook's rotation section names with a local restart proof.
# The other values there need the owner's provider or identity provider account.
#
# Usage:
#   scripts/rehearse-key-rotation.sh
#
# Environment:
#   KEEP=1       leave the project, volumes and working directory for inspection
#   SDK_IMAGE    image used to remove root-owned files (default mcr.microsoft.com/dotnet/sdk:10.0)
#
# Requirements: docker with the compose plugin, bash.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROJECT=rma-key-rotation-rehearsal-$$
PACK="$REPO_ROOT/docker-compose.prod.yml"
SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector@sha256:484e838076e04939d27d3e176e91c86eea96236126023be8d3059761122e579f}

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"

. "$REPO_ROOT/scripts/rehearsal-lib.sh"
rehearsal_init rehearse-key-rotation 0

rehearsal_extra_cleanup() {
    if [ -d "$WORK" ]; then
        "$REAL_DOCKER" run --rm -v "$(hostpath "$WORK"):/work" "$SDK_IMAGE" \
            bash -lc 'find /work -mindepth 1 -delete' >/dev/null 2>&1 || true
    fi
}

rehearsal_write_env rotation-rehearsal

old_audit_key=$(printf 'rotation-rehearsal-old-audit-hash-key' | base64 | tr -d '\n')
printf 'MCP_AUDIT_HASH_KEY=%s\n' "$old_audit_key" >>"$ENV_FILE"

# Connect from the rehearsal network, not from inside postgres: its loopback pg_hba rules trust
# 127.0.0.1, so a psql on the server container would accept any password.
psql_network() {
    local password=$1
    PGPASSWORD="$password" "$REAL_DOCKER" run --rm -e PGPASSWORD --network "${PROJECT}_default" \
        --entrypoint psql "$PG_IMAGE" -h postgres -U rmauser -d rmaprod -tAc 'select 1' 2>/dev/null
}

replace_env() {
    local name=$1 value=$2
    local tmp="$WORK/prod.env.next"
    sed "s|^${name}=.*|${name}=${value}|" "$ENV_FILE" >"$tmp"
    mv "$tmp" "$ENV_FILE"
}

post_signed_webhook() {
    local secret=$1 event_id=$2 timestamp payload signature header
    timestamp=$(date +%s)
    payload=$(printf '{"id":"%s","type":"customer.created","data":{"object":{}}}' "$event_id")

    if command -v openssl >/dev/null 2>&1; then
        signature=$(printf '%s.%s' "$timestamp" "$payload" | openssl dgst -sha256 -hmac "$secret" \
            | awk '{print $NF}' | tr 'A-F' 'a-f')
    elif command -v perl >/dev/null 2>&1; then
        signature=$(DATA="$timestamp.$payload" SECRET="$secret" \
            perl -MDigest::SHA=hmac_sha256_hex -e 'print hmac_sha256_hex($ENV{DATA}, $ENV{SECRET})')
    else
        echo "post_signed_webhook: openssl or perl is required to sign the webhook rehearsal" >&2
        return 1
    fi

    header="t=$timestamp,v1=$signature"

    # The web service publishes no port, so the request is sent from inside its container over
    # loopback, the way rehearsal_http_status asks its questions.
    compose exec -T \
        -e PAYLOAD="$payload" -e HEADER="$header" web bash -c '
            exec 3<>/dev/tcp/127.0.0.1/8080 || exit 1
            len=${#PAYLOAD}
            printf "POST /payments/stripe/webhook HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nStripe-Signature: %s\r\nContent-Length: %s\r\nConnection: close\r\n\r\n%s" "$HEADER" "$len" "$PAYLOAD" >&3
            head -1 <&3
        ' 2>/dev/null | tr -d '\r' | awk '{print $2}'
}

printf '\n== key-rotation rehearsal: local production pack, no owner account\n'

if ! GIT_REVISION=rotation-rehearsal compose build web mcp rag migrate >"$WORK/build.log" 2>&1; then
    fail "the local pack builds" "last lines of the build log:"
    tail -12 "$WORK/build.log" | sed 's/^/          /' >&2
    rehearsal_finish
fi
pass "web, mcp, rag and migrate images build from this checkout"

if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
    fail "postgres starts" "$(tail -6 "$WORK/postgres.log")"
    rehearsal_finish
fi
pass "throwaway postgres is ready"

if ! compose run --rm migrate migrate >"$WORK/migrate.log" 2>&1; then
    fail "migrations apply" "last lines:"
    tail -12 "$WORK/migrate.log" | sed 's/^/          /' >&2
    rehearsal_finish
fi
pass "migrations apply on the throwaway database"

if ! compose up -d --wait --no-build web mcp rag >"$WORK/up.log" 2>&1; then
    fail "web, mcp and rag start" "last lines:"
    tail -12 "$WORK/up.log" | sed 's/^/          /' >&2
    rehearsal_finish
fi

if rehearsal_wait_web_ready; then
    pass "the initial web host answers /health/ready with 200"
else
    fail "the initial web host is ready" "$(compose logs web --tail 12 2>&1 | tr '\n' ' ')"
fi

if [ "$(rehearsal_http_status mcp /health)" = 200 ]; then
    pass "the initial mcp host answers /health with 200"
else
    fail "the initial mcp host is ready" "$(compose logs mcp --tail 12 2>&1 | tr '\n' ' ')"
fi

if [ "$(rehearsal_http_status_from web rag /health)" = 200 ]; then
    pass "the initial rag host answers /health with 200"
else
    fail "the initial rag host is ready" "$(compose logs rag --tail 12 2>&1 | tr '\n' ' ')"
fi

old_operator=rotation-rehearsal-operator-key
new_operator=rotation-rehearsal-new-operator-key
replace_env RMA_OPERATIONS_KEY "$new_operator"
if ! compose up -d --wait --no-build --force-recreate web >"$WORK/web-rotate.log" 2>&1; then
    fail "web recreates with the new operator key" "$(tail -8 "$WORK/web-rotate.log")"
else
    rehearsal_wait_web_ready || true
    if [ "$(rehearsal_http_status web /metrics "$new_operator")" = 200 ] && [ "$(rehearsal_http_status web /metrics "$old_operator")" = 404 ]; then
        pass "rotated RMA_OPERATIONS_KEY: new key 200, old key 404"
    else
        fail "rotated RMA_OPERATIONS_KEY is enforced" \
            "new=$(rehearsal_http_status web /metrics "$new_operator") old=$(rehearsal_http_status web /metrics "$old_operator")"
    fi
fi

old_db=rotation-rehearsal-db-password
new_db=rotation-rehearsal-new-db-password
if compose exec -T postgres psql -U rmauser -d rmaprod -v ON_ERROR_STOP=1 \
    -c "ALTER ROLE rmauser WITH PASSWORD '$new_db';" >"$WORK/db-alter.log" 2>&1; then
    replace_env POSTGRES_PASSWORD "$new_db"
    if ! compose up -d --wait --no-build --force-recreate web >"$WORK/web-db.log" 2>&1; then
        fail "web recreates with the new database password" "$(tail -8 "$WORK/web-db.log")"
    elif rehearsal_wait_web_ready; then
        if psql_network "$old_db" >/dev/null; then
            fail "old database password is refused" "a connection from the rehearsal network with the old password still succeeded"
        elif psql_network "$new_db" >/dev/null; then
            pass "rotated POSTGRES_PASSWORD: old password refused, new accepted and web /health/ready is 200"
        else
            fail "new database password is accepted" "a connection from the rehearsal network with the new password failed"
        fi
    else
        fail "web is ready with the new database password" "$(compose logs web --tail 12 2>&1 | tr '\n' ' ')"
    fi
else
    fail "database password changes in the throwaway role" "$(tail -6 "$WORK/db-alter.log")"
fi

new_audit_key=$(printf 'rotation-rehearsal-new-audit-hash-key' | base64 | tr -d '\n')
replace_env MCP_AUDIT_HASH_KEY "$new_audit_key"
if ! compose up -d --wait --no-build --force-recreate mcp >"$WORK/mcp-rotate.log" 2>&1; then
    fail "mcp recreates with the new audit hash key" "$(tail -8 "$WORK/mcp-rotate.log")"
elif [ "$(rehearsal_http_status mcp /health)" = 200 ]; then
    pass "rotated MCP_AUDIT_HASH_KEY: mcp recreates and /health is 200"
else
    fail "mcp is healthy after rotating MCP_AUDIT_HASH_KEY" "$(rehearsal_http_status mcp /health)"
fi

old_rag=rotation-rehearsal-rag-key
new_rag=rotation-rehearsal-new-rag-key
replace_env RAG_ADMIN_KEY "$new_rag"
if ! compose up -d --wait --no-build --force-recreate rag >"$WORK/rag-rotate.log" 2>&1; then
    fail "rag recreates with the new admin key" "$(tail -8 "$WORK/rag-rotate.log")"
elif [ "$(rehearsal_http_status_from web rag /diagnostics "$new_rag")" = 200 ] \
    && [ "$(rehearsal_http_status_from web rag /diagnostics "$old_rag")" = 404 ]; then
    pass "rotated RAG_ADMIN_KEY: new key 200, old key 404"
else
    fail "rotated RAG_ADMIN_KEY is enforced" \
        "new=$(rehearsal_http_status_from web rag /diagnostics "$new_rag") old=$(rehearsal_http_status_from web rag /diagnostics "$old_rag")"
fi

old_webhook=whsec_rotation_rehearsal_key
new_webhook=whsec_rotation_rehearsal_new_key
replace_env STRIPE_WEBHOOK_SECRET "$new_webhook"
if ! compose up -d --wait --no-build --force-recreate web >"$WORK/web-webhook.log" 2>&1; then
    fail "web recreates with the new webhook secret" "$(tail -8 "$WORK/web-webhook.log")"
elif ! rehearsal_wait_web_ready; then
    fail "web is ready with the new webhook secret" "$(compose logs web --tail 12 2>&1 | tr '\n' ' ')"
else
    new_status=$(post_signed_webhook "$new_webhook" "evt_rotation_new") || new_status=""
    old_status=$(post_signed_webhook "$old_webhook" "evt_rotation_old") || old_status=""
    if [ "$new_status" = 200 ] && [ "$old_status" = 400 ]; then
        pass "rotated STRIPE_WEBHOOK_SECRET: new secret 200, old secret 400"
    else
        fail "rotated STRIPE_WEBHOOK_SECRET is enforced" "new=$new_status old=$old_status"
    fi
fi

rehearsal_finish "all key-rotation rehearsal checks passed"
