#!/usr/bin/env bash
#
# Shared helpers for the local rehearsal scripts (scripts/rehearse-*.sh and the other local drills).
#
# A script sets PROJECT, PACK, ENV_FILE and WORK, sources this file and calls
# `rehearsal_init <name>`. OVERRIDE adds a second compose file. KEEP=1 leaves the containers and
# working directory for inspection. A script can set REHEARSAL_KEEP_NOTE and define
# rehearsal_extra_cleanup to remove its own container, images or root-owned files. A script that
# keeps its own cleanup trap calls `rehearsal_check_tools <name>` instead of rehearsal_init.

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

# docker.exe reads host paths rather than the shell's /c/... form.
dockerpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -m "$1"
    else
        printf '%s' "$1"
    fi
}

hostpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

rehearsal_check_tools() {
    local name=$1
    local require_curl=${2:-1}
    command -v docker >/dev/null 2>&1 || { echo "$name: docker is required" >&2; exit 2; }
    if [ "$require_curl" = 1 ]; then
        command -v curl >/dev/null 2>&1 || { echo "$name: curl is required" >&2; exit 2; }
    fi
    REAL_DOCKER=$(command -v docker)
    if command -v cygpath >/dev/null 2>&1; then
        REAL_DOCKER=$(cygpath -u "$REAL_DOCKER")
    fi
}

rehearsal_init() {
    rehearsal_check_tools "$@"
    trap rehearsal_cleanup EXIT
}

compose() {
    local files=(-p "$PROJECT" -f "$(dockerpath "$PACK")")
    if [ -n "${OVERRIDE:-}" ]; then
        files+=(-f "$(dockerpath "$OVERRIDE")")
    fi
    MSYS_NO_PATHCONV=1 "$REAL_DOCKER" compose "${files[@]}" \
        --env-file "$(dockerpath "$ENV_FILE")" "$@"
}

rehearsal_wait_for_http() {
    local url=$1
    local attempts=${2:-40}
    local _
    for _ in $(seq 1 "$attempts"); do
        if curl -fsS "$url" >/dev/null 2>&1; then
            return 0
        fi
        sleep 0.5
    done
    return 1
}

rehearsal_http_status() {
    local service=$1 path=$2 key=${3:-}
    compose exec -T "$service" bash -c \
        "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET $path HTTP/1.1\\r\\nHost: localhost\\r\\nX-Rag-Admin-Key: $key\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -1 <&3" \
        2>/dev/null | tr -d '\r' | awk '{print $2}'
}

# Ask a service on the rehearsal network from inside another service's container. A chiseled image
# such as rag has no shell, so the request must come from a service that has one; `web` carries the
# same probe and reaches `rag:8080` over the project's internal network.
rehearsal_http_status_from() {
    local from=$1 target=$2 path=$3 key=${4:-}
    compose exec -T "$from" bash -c \
        "exec 3<>/dev/tcp/$target/8080 && printf 'GET $path HTTP/1.1\\r\\nHost: $target\\r\\nX-Rag-Admin-Key: $key\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -1 <&3" \
        2>/dev/null | tr -d '\r' | awk '{print $2}'
}

rehearsal_wait_web_ready() {
    local _i
    for _i in $(seq 1 90); do
        if [ "$(rehearsal_http_status web /health/ready)" = 200 ]; then
            return 0
        fi
        sleep 1
    done
    return 1
}

rehearsal_remove_project_images() {
    for image in $("$REAL_DOCKER" images --format '{{.Repository}}' 2>/dev/null \
        | grep "^${PROJECT}-" | sort -u); do
        "$REAL_DOCKER" image rm "$image" >/dev/null 2>&1 || true
    done
}

rehearsal_cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: project %s, %s, working directory %s\n' \
            "$PROJECT" "${REHEARSAL_KEEP_NOTE:-no extra note}" "$WORK"
        return
    fi

    if [ -n "${FAKE:-}" ]; then
        "$REAL_DOCKER" rm -f "$FAKE" >/dev/null 2>&1 || true
    fi
    if [ -f "$ENV_FILE" ]; then
        compose down -v --remove-orphans >/dev/null 2>&1 || true
    fi
    "$REAL_DOCKER" network rm "${PROJECT}_default" >/dev/null 2>&1 || true
    rehearsal_remove_project_images
    if declare -F rehearsal_extra_cleanup >/dev/null 2>&1; then
        rehearsal_extra_cleanup
    fi
    rm -rf "$WORK" 2>/dev/null || true
}

rehearsal_finish() {
    if [ "$failures" -ne 0 ]; then
        printf '\n%d check(s) failed\n' "$failures"
        exit 1
    fi
    if [ -n "${1:-}" ]; then
        printf '\n%s\n' "$1"
    fi
}

rehearsal_write_env() {
    local label=$1
    local target=${2:-$ENV_FILE}
    local key_label=${label//-/_}
    cat >"$target" <<EOF
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=$label-db-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.$label.invalid
RMA_MCP_HOST=mcp.$label.invalid
ACME_EMAIL=ops@$label.invalid
RMA_OPERATIONS_KEY=$label-operator-key
OIDC_AUTHORITY=https://idp.$label.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=$label-oidc-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_test_${key_label}_key
STRIPE_WEBHOOK_SECRET=whsec_${key_label}_key
RAG_ADMIN_KEY=$label-rag-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.$label.invalid/v1
EOF
}

rehearsal_prepare_database() {
    if ! compose build migrate >"$WORK/build.log" 2>&1; then
        fail "the migrate image builds" "$(tail -8 "$WORK/build.log" | tr '\n' ' ')"
        exit 1
    fi
    pass "migrate image builds"

    if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
        fail "throwaway postgres starts" "$(tail -8 "$WORK/postgres.log" | tr '\n' ' ')"
        exit 1
    fi
}

rehearsal_start_fake_endpoint() {
    local description=$1
    if ! MSYS_NO_PATHCONV=1 "$REAL_DOCKER" run -d --name "$FAKE" \
        --network "${PROJECT}_default" --network-alias "$FAKE_ALIAS" \
        -p "127.0.0.1::8080" -v "$(dockerpath "$WORK"):/etc/caddy:ro" "$CADDY_IMAGE" \
        caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null; then
        fail "the $description starts" "docker run for $CADDY_IMAGE failed"
        exit 1
    fi

    FAKE_PORT=$("$REAL_DOCKER" port "$FAKE" 8080/tcp | head -n 1 | sed 's/.*://')
    if ! rehearsal_wait_for_http "http://127.0.0.1:$FAKE_PORT/health" 40; then
        fail "the $description answers" "http://127.0.0.1:$FAKE_PORT/health did not answer"
        exit 1
    fi
    pass "$description answers on the throwaway network"
}

rehearsal_fake_logs() {
    "$REAL_DOCKER" logs "$FAKE" 2>&1 || true
}
