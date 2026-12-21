#!/usr/bin/env bash
#
# Rehearse the registry image path on a throwaway local registry, with no owner account or second
# host. It starts registry:2 on 127.0.0.1, pushes the four production images with
# scripts/push-images.sh, removes the local tags, and pulls the same images back through
# deploy/compose.registry.yml. It then starts a second throwaway pack from the pulled images and
# rotates RMA_OPERATIONS_KEY there: the new key answers 200 on /metrics and the old key 404.
#
# Usage:
#   scripts/rehearse-local-registry.sh
#
# Environment:
#   KEEP=1       leave the registry, images and working directory for inspection
#   REGISTRY_PORT  host port for the local registry, default 15000
#
# Requirements: docker with the compose plugin, bash, curl.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

PROJECT=rma-local-registry-rehearsal-$$
REGISTRY_NAME="rma-local-registry-$$"
REGISTRY_PORT=${REGISTRY_PORT:-15000}
REGISTRY_IMAGE=${REGISTRY_IMAGE:-registry@sha256:a3d8aaa63ed8681a604f1dea0aa03f100d5895b6a58ace528858a7b332415373}
PACK="$REPO_ROOT/docker-compose.prod.yml"
OVERRIDE="$REPO_ROOT/deploy/compose.registry.yml"
REVISION="local-registry-$$"

WORK=$(mktemp -d)
ENV_FILE="$WORK/prod.env"

. "$REPO_ROOT/scripts/rehearsal-lib.sh"
REHEARSAL_KEEP_NOTE="registry container $REGISTRY_NAME on 127.0.0.1:$REGISTRY_PORT"
rehearsal_init rehearse-local-registry

remove_image_ref() {
    "$REAL_DOCKER" image rm "$1" >/dev/null 2>&1 || true
}

remove_rehearsal_images() {
    for name in web mcp rag dbadmin; do
        remove_image_ref "rma-$name:$REVISION"
        remove_image_ref "127.0.0.1:$REGISTRY_PORT/aienabledrma/rma-$name:$REVISION"
    done
}

rehearsal_extra_cleanup() {
    "$REAL_DOCKER" logout "127.0.0.1:$REGISTRY_PORT" >/dev/null 2>&1 || true
    "$REAL_DOCKER" rm -f "$REGISTRY_NAME" >/dev/null 2>&1 || true
    remove_rehearsal_images
}

rehearsal_write_env registry-rehearsal
cat >>"$ENV_FILE" <<EOF
RMA_IMAGE_REGISTRY=127.0.0.1:$REGISTRY_PORT/aienabledrma
RMA_IMAGE_TAG=$REVISION
EOF
audit_key=$(printf 'registry-rehearsal-audit-hash-key-01' | base64 | tr -d '\n')
printf 'MCP_AUDIT_HASH_KEY=%s\n' "$audit_key" >>"$ENV_FILE"

printf '\n== local registry rehearsal: push four images and pull them through the override\n'

if ! MSYS_NO_PATHCONV=1 "$REAL_DOCKER" run -d --name "$REGISTRY_NAME" \
    -p "127.0.0.1:$REGISTRY_PORT:5000" "$REGISTRY_IMAGE" >/dev/null; then
    fail "the local registry starts" "docker run for $REGISTRY_IMAGE failed"
    exit 1
fi

registry_ready=0
for _ in $(seq 1 40); do
    if curl -fsS "http://127.0.0.1:$REGISTRY_PORT/v2/" >/dev/null 2>&1; then
        registry_ready=1
        break
    fi
    sleep 0.5
done
if [ "$registry_ready" != 1 ]; then
    fail "the local registry answers" "http://127.0.0.1:$REGISTRY_PORT/v2/ did not answer"
    exit 1
fi
pass "local registry answers on 127.0.0.1:$REGISTRY_PORT"

if ! REGISTRY_HOST="127.0.0.1:$REGISTRY_PORT" \
    REGISTRY_USER=drill \
    REGISTRY_TOKEN=local-registry-rehearsal-token \
    REGISTRY_NAMESPACE=aienabledrma \
    GIT_REVISION="$REVISION" \
    ./scripts/push-images.sh >"$WORK/push.log" 2>&1; then
    fail "push-images.sh pushes all four images" "$(tail -8 "$WORK/push.log" | tr '\n' ' ')"
    exit 1
fi
if grep -q "local-registry-rehearsal-token" "$WORK/push.log"; then
    fail "the push log redacts the registry token" "the token appeared in the push output"
else
    pass "push-images.sh pushed all four images with the token redacted"
fi

pushed=1
for name in rma-web rma-mcp rma-rag rma-dbadmin; do
    tags=$(curl -fsS "http://127.0.0.1:$REGISTRY_PORT/v2/aienabledrma/$name/tags/list" 2>/dev/null || true)
    if ! printf '%s' "$tags" | grep -q "\"$REVISION\""; then
        fail "the registry lists $name:$REVISION" "$tags"
        pushed=0
    fi
done
if [ "$pushed" = 1 ]; then
    pass "the registry lists all four pushed tags"
fi

remove_rehearsal_images

if ! compose --profile ops pull web mcp rag migrate >"$WORK/pull.log" 2>&1; then
    fail "the compose registry override pulls all four images" "$(tail -8 "$WORK/pull.log" | tr '\n' ' ')"
else
    confirmed=1
    for name in rma-web rma-mcp rma-rag rma-dbadmin; do
        ref="127.0.0.1:$REGISTRY_PORT/aienabledrma/$name:$REVISION"
        if ! "$REAL_DOCKER" image inspect "$ref" >/dev/null 2>&1; then
            fail "the pulled image $name exists locally" "$ref is missing after compose pull"
            confirmed=0
        fi
    done
    if [ "$confirmed" = 1 ]; then
        pass "the compose registry override pulled web, mcp, rag and migrate"
    fi

    label=$("$REAL_DOCKER" image inspect \
        "127.0.0.1:$REGISTRY_PORT/aienabledrma/rma-web:$REVISION" \
        --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' 2>/dev/null || true)
    if [ "$label" = "$REVISION" ]; then
        pass "the pulled web image carries the rehearsal revision label"
    else
        fail "the pulled web image carries the rehearsal revision label" "label was '$label'"
    fi

    images=$(compose --profile ops config --images 2>/dev/null | sort || true)
    configured=1
    for name in rma-web rma-mcp rma-rag rma-dbadmin; do
        if ! printf '%s\n' "$images" | grep -Fxq "127.0.0.1:$REGISTRY_PORT/aienabledrma/$name:$REVISION"; then
            fail "compose resolves $name to the registry image" "resolved images: $images"
            configured=0
        fi
    done
    if [ "$configured" = 1 ]; then
        pass "compose resolves all four services to the registry images"
    fi
fi

# A pulling host builds nothing: start the pack from the pulled images and rotate its key there.
if ! compose up -d --wait postgres >"$WORK/postgres.log" 2>&1; then
    fail "the pulled-image pack starts postgres" "$(tail -6 "$WORK/postgres.log" | tr '\n' ' ')"
elif ! compose run --rm migrate migrate >"$WORK/migrate.log" 2>&1; then
    fail "the pulled-image pack applies migrations" "$(tail -8 "$WORK/migrate.log" | tr '\n' ' ')"
elif ! compose up -d --wait --no-build web mcp >"$WORK/up.log" 2>&1; then
    fail "the pulled-image pack starts web and mcp" "$(tail -8 "$WORK/up.log" | tr '\n' ' ')"
elif ! rehearsal_wait_web_ready; then
    fail "the pulled-image pack answers /health/ready" "$(compose logs web --tail 12 2>&1 | tr '\n' ' ')"
else
    pass "a second pack starts from the pulled registry images"

    old_operator=registry-rehearsal-operator-key
    new_operator=registry-rehearsal-new-operator-key
    sed "s|^RMA_OPERATIONS_KEY=.*|RMA_OPERATIONS_KEY=${new_operator}|" "$ENV_FILE" >"$ENV_FILE.next"
    mv "$ENV_FILE.next" "$ENV_FILE"
    if ! compose up -d --wait --no-build --force-recreate web >"$WORK/rotate.log" 2>&1; then
        fail "web recreates from the pulled image with the new operator key" "$(tail -8 "$WORK/rotate.log" | tr '\n' ' ')"
    elif rehearsal_wait_web_ready \
        && [ "$(rehearsal_http_status web /metrics "$new_operator")" = 200 ] \
        && [ "$(rehearsal_http_status web /metrics "$old_operator")" = 404 ]; then
        pass "rotated RMA_OPERATIONS_KEY on the pulled-image pack: new key 200, old key 404"
    else
        fail "rotated RMA_OPERATIONS_KEY is enforced on the pulled-image pack" \
            "new=$(rehearsal_http_status web /metrics "$new_operator") old=$(rehearsal_http_status web /metrics "$old_operator")"
    fi
fi

rehearsal_finish "all local registry rehearsal checks passed"
