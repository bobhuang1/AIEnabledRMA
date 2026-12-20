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
#      difference itself is covered by AuditHashAndReturnsTests.
#
# Usage:
#   scripts/rehearse-key-rotation.sh
#
# Environment:
#   KEEP=1       leave the project, volumes and working directory for inspection
#   SDK_IMAGE    image used to remove root-owned files (default mcr.microsoft.com/dotnet/sdk:10.0)
#
# Requirements: docker with the compose plugin, bash, curl not needed (probes use bash /dev/tcp).

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROJECT=rma-key-rotation-rehearsal
PACK="$REPO_ROOT/docker-compose.prod.yml"
SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector@sha256:484e838076e04939d27d3e176e91c86eea96236126023be8d3059761122e579f}

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

winpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

command -v docker >/dev/null 2>&1 || { echo "rehearse-key-rotation: docker is required" >&2; exit 2; }
REAL_DOCKER=$(command -v docker)
if command -v cygpath >/dev/null 2>&1; then
    REAL_DOCKER=$(cygpath -u "$REAL_DOCKER")
fi

cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: project %s, working directory %s\n' "$PROJECT" "$WORK"
        return
    fi

    "$REAL_DOCKER" compose -p "$PROJECT" -f "$(winpath "$PACK")" --env-file "$(winpath "$ENV_FILE")" \
        down -v --remove-orphans >/dev/null 2>&1 || true
    "$REAL_DOCKER" network rm "${PROJECT}_default" >/dev/null 2>&1 || true

    for image in $("$REAL_DOCKER" images --format '{{.Repository}}' 2>/dev/null \
        | grep "^${PROJECT}-" | sort -u); do
        "$REAL_DOCKER" image rm "$image" >/dev/null 2>&1 || true
    done

    if [ -d "$WORK" ]; then
        "$REAL_DOCKER" run --rm -v "$(winpath "$WORK"):/work" "$SDK_IMAGE" \
            bash -lc 'find /work -mindepth 1 -delete' >/dev/null 2>&1 || true
        rm -rf "$WORK" >/dev/null 2>&1 || true
    fi
}
trap cleanup EXIT

cat >"$ENV_FILE" <<'EOF'
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=rotation-rehearsal-old-db-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.rehearsal.invalid
RMA_MCP_HOST=mcp.rehearsal.invalid
ACME_EMAIL=ops@rehearsal.invalid
RMA_OPERATIONS_KEY=rotation-rehearsal-old-operator-key
OIDC_AUTHORITY=https://idp.rehearsal.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=rotation-rehearsal-synthetic-client-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_test_rehearsal_key
STRIPE_WEBHOOK_SECRET=whsec_rehearsal_key
RAG_ADMIN_KEY=rotation-rehearsal-old-rag-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.rehearsal.invalid/v1
EOF

old_audit_key=$(printf 'rotation-rehearsal-old-audit-hash-key' | base64 | tr -d '\n')
printf 'MCP_AUDIT_HASH_KEY=%s\n' "$old_audit_key" >>"$ENV_FILE"

compose() {
    "$REAL_DOCKER" compose -p "$PROJECT" -f "$(winpath "$PACK")" --env-file "$(winpath "$ENV_FILE")" "$@"
}

http_status() {
    local service=$1 path=$2 key=${3:-}
    compose exec -T "$service" bash -c \
        "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET $path HTTP/1.1\r\nHost: localhost\r\nX-Rag-Admin-Key: $key\r\nConnection: close\r\n\r\n' >&3 && head -1 <&3" \
        2>/dev/null | tr -d '\r' | awk '{print $2}'
}

wait_ready() {
    local _i
    for _i in $(seq 1 90); do
        if [ "$(http_status web /health/ready)" = 200 ]; then
            return 0
        fi
        sleep 1
    done
    return 1
}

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

printf '\n== key-rotation rehearsal: local production pack, no owner account\n'

if ! GIT_REVISION=rotation-rehearsal compose build web mcp migrate >"$WORK/build.log" 2>&1; then
    fail "the local pack builds" "last lines of the build log:"
    tail -12 "$WORK/build.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi
pass "web, mcp and migrate images build from this checkout"

if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
    fail "postgres starts" "$(tail -6 "$WORK/postgres.log")"
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi
pass "throwaway postgres is ready"

if ! compose run --rm migrate migrate >"$WORK/migrate.log" 2>&1; then
    fail "migrations apply" "last lines:"
    tail -12 "$WORK/migrate.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi
pass "migrations apply on the throwaway database"

if ! compose up -d --wait --no-build web mcp >"$WORK/up.log" 2>&1; then
    fail "web and mcp start" "last lines:"
    tail -12 "$WORK/up.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

if wait_ready; then
    pass "the initial web host answers /health/ready with 200"
else
    fail "the initial web host is ready" "$(compose logs web --tail 12 2>&1 | tr '\n' ' ')"
fi

if [ "$(http_status mcp /health)" = 200 ]; then
    pass "the initial mcp host answers /health with 200"
else
    fail "the initial mcp host is ready" "$(compose logs mcp --tail 12 2>&1 | tr '\n' ' ')"
fi

old_operator=rotation-rehearsal-old-operator-key
new_operator=rotation-rehearsal-new-operator-key
replace_env RMA_OPERATIONS_KEY "$new_operator"
if ! compose up -d --wait --no-build --force-recreate web >"$WORK/web-rotate.log" 2>&1; then
    fail "web recreates with the new operator key" "$(tail -8 "$WORK/web-rotate.log")"
else
    wait_ready || true
    if [ "$(http_status web /metrics "$new_operator")" = 200 ] && [ "$(http_status web /metrics "$old_operator")" = 404 ]; then
        pass "rotated RMA_OPERATIONS_KEY: new key 200, old key 404"
    else
        fail "rotated RMA_OPERATIONS_KEY is enforced" \
            "new=$(http_status web /metrics "$new_operator") old=$(http_status web /metrics "$old_operator")"
    fi
fi

old_db=rotation-rehearsal-old-db-password
new_db=rotation-rehearsal-new-db-password
if compose exec -T postgres psql -U rmauser -d rmaprod -v ON_ERROR_STOP=1 \
    -c "ALTER ROLE rmauser WITH PASSWORD '$new_db';" >"$WORK/db-alter.log" 2>&1; then
    replace_env POSTGRES_PASSWORD "$new_db"
    if ! compose up -d --wait --no-build --force-recreate web >"$WORK/web-db.log" 2>&1; then
        fail "web recreates with the new database password" "$(tail -8 "$WORK/web-db.log")"
    elif wait_ready; then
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
elif [ "$(http_status mcp /health)" = 200 ]; then
    pass "rotated MCP_AUDIT_HASH_KEY: mcp recreates and /health is 200"
else
    fail "mcp is healthy after rotating MCP_AUDIT_HASH_KEY" "$(http_status mcp /health)"
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

printf '\nall key-rotation rehearsal checks passed\n'
