#!/usr/bin/env bash
#
# Prove the production Caddyfile serves both front doors over HTTPS with a trusted certificate,
# without a public DNS name or an ACME account.
#
# Caddy issues an internal certificate for localhost names, so the committed Caddyfile runs
# unchanged with RMA_WEB_HOST=localhost and RMA_MCP_HOST=mcp.localhost. Two stub upstreams answer
# the names `web` and `mcp` on the test network, exactly as the compose pack does. The test reads
# Caddy's local root certificate from the proxy container and verifies two real HTTPS requests
# against it: the Web route answers on /health/ready and the MCP route answers on /health. That
# exercises the site blocks, the reverse_proxy targets and the certificate path that a trial needs.
#
# Usage:
#   scripts/verify-proxy.sh
#
# Environment:
#   CADDY_IMAGE  pinned by default to the image docker-compose.prod.yml uses
#
# Requirements: docker, curl. Starts three throwaway containers on a private network.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

CADDY_IMAGE=${CADDY_IMAGE:-caddy:2.10-alpine@sha256:4c6e91c6ed0e2fa03efd5b44747b625fec79bc9cd06ac5235a779726618e530d}

command -v docker >/dev/null 2>&1 || { echo "verify-proxy: docker is required" >&2; exit 2; }
command -v curl >/dev/null 2>&1 || { echo "verify-proxy: curl is required" >&2; exit 2; }

hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

WORK=$(mktemp -d)
NET="rma-proxy-test-$$"
WEB="rma-proxy-web-$$"
MCP="rma-proxy-mcp-$$"
PROXY="rma-proxy-front-$$"

cleanup() {
    docker rm -f "$PROXY" "$WEB" "$MCP" >/dev/null 2>&1 || true
    docker network rm "$NET" >/dev/null 2>&1 || true
    rm -rf "$WORK"
}
trap cleanup EXIT

fail() {
    printf 'FAIL  verify-proxy\n        %s\n' "$1" >&2
    if [ -n "${2:-}" ]; then
        printf '%s\n' "$2" >&2
    fi
    exit 1
}

start_stub() {
    local name=$1 alias=$2 body=$3

    mkdir -p "$WORK/$alias"
    cat > "$WORK/$alias/Caddyfile" <<EOF
{
    admin off
    auto_https off
}
:8080 {
    respond "$body" 200
}
EOF

    MSYS_NO_PATHCONV=1 docker run -d --name "$name" --network "$NET" --network-alias "$alias" \
        -v "$(hostpath "$WORK/$alias"):/etc/caddy:ro" "$CADDY_IMAGE" \
        caddy run --config /etc/caddy/Caddyfile --adapter caddyfile >/dev/null
}

docker network create "$NET" >/dev/null

start_stub "$WEB" web web-upstream
start_stub "$MCP" mcp mcp-upstream

# The committed Caddyfile is mounted unchanged. localhost and 127.0.0.1 make Caddy use its internal
# CA, so no ACME challenge or public name is involved.
MSYS_NO_PATHCONV=1 docker run -d --name "$PROXY" --network "$NET" \
    -p 127.0.0.1::443 \
    -e RMA_WEB_HOST=localhost \
    -e RMA_MCP_HOST=mcp.localhost \
    -e ACME_EMAIL=ops@rma.test \
    -v "$(hostpath "$REPO_ROOT/deploy/Caddyfile"):/etc/caddy/Caddyfile:ro" \
    "$CADDY_IMAGE" >/dev/null

# Wait for the proxy to publish its HTTPS port before asking for files inside it.
port=""
for _ in $(seq 1 60); do
    if ! docker inspect -f '{{.State.Running}}' "$PROXY" 2>/dev/null | grep -q true; then
        fail "the proxy stays running" "$(docker logs "$PROXY" 2>&1 | tail -20)"
    fi

    port=$(docker port "$PROXY" 443/tcp 2>/dev/null | head -n 1 | sed 's/.*://')
    if [ -n "$port" ]; then
        break
    fi

    sleep 1
done

if [ -z "$port" ]; then
    fail "the proxy publishes its HTTPS port" "$(docker logs "$PROXY" 2>&1 | tail -20)"
fi

root_cert="$WORK/root.crt"
copy_error=""
certificate_ready=0
for _ in $(seq 1 90); do
    if ! docker inspect -f '{{.State.Running}}' "$PROXY" 2>/dev/null | grep -q true; then
        fail "the proxy stays running" "$(docker logs "$PROXY" 2>&1 | tail -20)"
    fi

    # docker.exe reads a Windows destination path; hostpath also keeps the copy correct when
    # MSYS2_ARG_CONV_EXCL is set in the caller's environment.
    if copy_error=$(docker cp "$PROXY:/data/caddy/pki/authorities/local/root.crt" "$(hostpath "$root_cert")" 2>&1) \
        && [ -s "$root_cert" ]; then
        certificate_ready=1
        break
    fi

    sleep 1
done

if [ "$certificate_ready" != 1 ]; then
    fail "the proxy produced its local root certificate" \
        "last docker cp error: ${copy_error:-none}
$(docker logs "$PROXY" 2>&1 | tail -20)"
fi

# The certificate is trusted through the local root CA, so verification is on. Windows' Schannel curl
# cannot learn that a private CA has no revocation list; disable only that check when the build has
# the option. OpenSSL curl ignores no policy here.
curl_options=(--noproxy '*' --cacert "$(hostpath "$root_cert")" --resolve "mcp.localhost:${port}:127.0.0.1")
if curl --help all 2>/dev/null | grep -q -- '--ssl-no-revoke'; then
    curl_options+=(--ssl-no-revoke)
fi

web_body=$(curl "${curl_options[@]}" -fsS "https://localhost:${port}/health/ready" 2>&1) \
    || fail "https://localhost:${port}/health/ready answers with a trusted certificate" "$web_body"

[ "$web_body" = "web-upstream" ] \
    || fail "the Web hostname reaches the web upstream" "got '$web_body'"

mcp_body=$(curl "${curl_options[@]}" -fsS "https://mcp.localhost:${port}/health" 2>&1) \
    || fail "https://mcp.localhost:${port}/health answers with a trusted certificate" "$mcp_body"

[ "$mcp_body" = "mcp-upstream" ] \
    || fail "the MCP hostname reaches the mcp upstream" "got '$mcp_body'"

printf '\nproxy: the committed Caddyfile serves both hosts over HTTPS with a trusted certificate\n'
