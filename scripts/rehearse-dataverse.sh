#!/usr/bin/env bash
#
# Rehearse the Dataverse case import against a fake local endpoint, with no Microsoft tenant or
# account. It starts a throwaway production pack with postgres and a fake Dataverse endpoint, then
# runs `migrate kb-cases --dataverse` in a dry run and checks the request path, the token exchange,
# the redacted report and the fake endpoint's request log.
#
# The drill sets DATAVERSE_ALLOW_LOCAL=true and DATAVERSE_AUTHORITY_BASE_URL to the fake endpoint.
# DbAdmin refuses the local setting in Production, so this run uses ASPNETCORE_ENVIRONMENT=Development.
#
# Usage:
#   scripts/rehearse-dataverse.sh
#
# Environment:
#   KEEP=1       leave the project, fake endpoint and working directory for inspection
#
# Requirements: docker with the compose plugin, bash, curl.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROJECT=rma-dataverse-rehearsal
PACK="$REPO_ROOT/docker-compose.prod.yml"
CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector@sha256:484e838076e04939d27d3e176e91c86eea96236126023be8d3059761122e579f}
FAKE="rma-fake-dataverse-$$"

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"
ARTIFACTS="$WORK/artifacts"
REPORT="$ARTIFACTS/dataverse-report.json"

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

dockerpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -m "$1"
    else
        printf '%s' "$1"
    fi
}

command -v docker >/dev/null 2>&1 || { echo "rehearse-dataverse: docker is required" >&2; exit 2; }
command -v curl >/dev/null 2>&1 || { echo "rehearse-dataverse: curl is required" >&2; exit 2; }
REAL_DOCKER=$(command -v docker)
if command -v cygpath >/dev/null 2>&1; then
    REAL_DOCKER=$(cygpath -u "$REAL_DOCKER")
fi

compose() {
    MSYS_NO_PATHCONV=1 "$REAL_DOCKER" compose -p "$PROJECT" \
        -f "$(dockerpath "$PACK")" --env-file "$(dockerpath "$ENV_FILE")" "$@"
}

cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: project %s, fake endpoint %s, working directory %s\n' "$PROJECT" "$FAKE" "$WORK"
        return
    fi

    "$REAL_DOCKER" rm -f "$FAKE" >/dev/null 2>&1 || true
    if [ -f "$ENV_FILE" ]; then
        compose down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    "$REAL_DOCKER" network rm "${PROJECT}_default" >/dev/null 2>&1 || true
    for image in $("$REAL_DOCKER" images --format '{{.Repository}}' 2>/dev/null \
        | grep "^${PROJECT}-" | sort -u); do
        "$REAL_DOCKER" image rm "$image" >/dev/null 2>&1 || true
    done
    rm -rf "$WORK" 2>/dev/null || true
}
trap cleanup EXIT

cat >"$ENV_FILE" <<'EOF'
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=dataverse-rehearsal-db-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.dataverse-rehearsal.invalid
RMA_MCP_HOST=mcp.dataverse-rehearsal.invalid
ACME_EMAIL=ops@dataverse-rehearsal.invalid
RMA_OPERATIONS_KEY=dataverse-rehearsal-operator-key
OIDC_AUTHORITY=https://idp.dataverse-rehearsal.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=dataverse-rehearsal-oidc-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_test_dataverse_rehearsal_key
STRIPE_WEBHOOK_SECRET=whsec_dataverse_rehearsal_key
RAG_ADMIN_KEY=dataverse-rehearsal-rag-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.dataverse-rehearsal.invalid/v1
DATAVERSE_BASE_URL=http://fake-dataverse:8080
DATAVERSE_TENANT_ID=11111111-2222-3333-4444-555555555555
DATAVERSE_CLIENT_ID=66666666-7777-8888-9999-000000000000
DATAVERSE_CLIENT_SECRET=dataverse-rehearsal-secret
DATAVERSE_AUTHORITY_BASE_URL=http://fake-dataverse:8080
DATAVERSE_ALLOW_LOCAL=true
EOF
audit_key=$(printf 'dataverse-rehearsal-audit-hash-key' | base64 | tr -d '\n')
printf 'MCP_AUDIT_HASH_KEY=%s\n' "$audit_key" >>"$ENV_FILE"

cat >"$WORK/Caddyfile" <<'EOF'
{
    admin off
    auto_https off
}
:8080 {
    log
    @health path /health
    handle @health {
        respond "ok" 200
    }
    @token {
        method POST
        path /11111111-2222-3333-4444-555555555555/oauth2/v2.0/token
    }
    handle @token {
        header Content-Type application/json
        respond `{"access_token":"fake-dataverse-token","expires_in":3600,"token_type":"Bearer"}` 200
    }
    @incidents {
        method GET
        path /api/data/v9.2/incidents*
        header Authorization "Bearer fake-dataverse-token"
    }
    handle @incidents {
        header Content-Type application/json
        respond `{"value":[{"incidentid":"11111111-2222-3333-4444-555555555555","title":"Cradle shows amber light","description":"Unit does not charge. Contact jane.doe@example.com.","statecode":1,"statuscode":2,"modifiedon":"2026-08-14T10:05:00Z","_productid_value@OData.Community.Display.V1.FormattedValue":"AX-200","Incident_Resolutions":[{"description":"Cleaned the charging contacts and reseated the battery.","actualend":"2026-08-14T10:00:00Z"}],"Incident_Annotation":[{"subject":"Bench check","notetext":"Contacts were dirty."}]}]}` 200
    }
    handle {
        respond "not found or unauthorized" 404
    }
}
EOF

printf '\n== fake Dataverse rehearsal: token endpoint, incidents request and redacted dry run\n'

if ! compose build migrate >"$WORK/build.log" 2>&1; then
    fail "the migrate image builds" "$(tail -8 "$WORK/build.log" | tr '\n' ' ')"
    exit 1
fi
pass "migrate image builds"

if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
    fail "throwaway postgres starts" "$(tail -8 "$WORK/postgres.log" | tr '\n' ' ')"
    exit 1
fi

if ! MSYS_NO_PATHCONV=1 "$REAL_DOCKER" run -d --name "$FAKE" \
    --network "${PROJECT}_default" --network-alias fake-dataverse \
    -p "127.0.0.1::8080" -v "$(dockerpath "$WORK"):/etc/caddy:ro" "$CADDY_IMAGE" \
    caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null; then
    fail "the fake Dataverse endpoint starts" "docker run for $CADDY_IMAGE failed"
    exit 1
fi

host_port=$("$REAL_DOCKER" port "$FAKE" 8080/tcp | head -n 1 | sed 's/.*://')
fake_ready=0
for _ in $(seq 1 40); do
    if curl -fsS "http://127.0.0.1:$host_port/health" >/dev/null 2>&1; then
        fake_ready=1
        break
    fi
    sleep 0.5
done
if [ "$fake_ready" != 1 ]; then
    fail "the fake Dataverse endpoint answers" "http://127.0.0.1:$host_port/health did not answer"
    exit 1
fi
pass "fake Dataverse endpoint answers on the throwaway network"

mkdir -p "$ARTIFACTS"
if ! compose run --rm -T \
    -e ASPNETCORE_ENVIRONMENT=Development \
    -e Embeddings__Provider=hashing \
    --no-deps \
    -v "$(dockerpath "$ARTIFACTS"):/artifacts" \
    migrate kb-cases --dataverse --report /artifacts/dataverse-report.json >"$WORK/run.log" 2>&1; then
    fail "kb-cases --dataverse completes a dry run" "$(tail -12 "$WORK/run.log" | tr '\n' ' ')"
else
    pass "kb-cases --dataverse completed a dry run"

    if [ -f "$REPORT" ] && grep -q '"Read": 1' "$REPORT" \
        && grep -q '"Prepared": 1' "$REPORT" && grep -q '"Quarantined": 0' "$REPORT"; then
        pass "the report shows one read and one prepared case, none quarantined"
    else
        fail "the report shows one read and one prepared case" "$(cat "$REPORT" 2>/dev/null || tail -12 "$WORK/run.log")"
    fi

    if grep -q "jane.doe@example.com" "$REPORT" 2>/dev/null; then
        fail "the report carries no case values" "the report contained the planted email address"
    else
        pass "the report carries no case values"
    fi
fi

logs=$("$REAL_DOCKER" logs "$FAKE" 2>&1 || true)
if printf '%s' "$logs" | grep -Fq '/11111111-2222-3333-4444-555555555555/oauth2/v2.0/token' \
    && printf '%s' "$logs" | grep -Fq '"method":"POST"'; then
    pass "the token request reached the fake authority"
else
    fail "the token request reached the fake authority" "request log did not show the token POST"
fi
if printf '%s' "$logs" | grep -Fq '/api/data/v9.2/incidents'; then
    pass "the incidents request reached the fake Web API"
else
    fail "the incidents request reached the fake Web API" "request log did not show the incidents GET"
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

printf '\nall fake Dataverse rehearsal checks passed\n'
