#!/usr/bin/env bash
#
# Build, tag and push the four production images to a container registry.
#
# The pack builds the Web, MCP, RAG and DbAdmin images on the host. A host that pulls images from a
# registry instead needs those images under references it can pull. This script builds each image
# from the current checkout, tags it with the checkout's commit, logs in with the token on stdin and
# pushes all four.
#
# Usage:
#   scripts/push-images.sh --dry-run
#   REGISTRY_HOST=registry.example.net REGISTRY_USER=deploy REGISTRY_TOKEN=... scripts/push-images.sh
#
# Environment:
#   REGISTRY_HOST       required. Registry host name, without a scheme or trailing slash.
#   REGISTRY_USER       required for a real push. Registry user name.
#   REGISTRY_TOKEN      required for a real push. Read from the environment and never printed.
#   REGISTRY_NAMESPACE  repository namespace, default aienabledrma.
#   GIT_REVISION        image tag, default the checkout's HEAD commit; a checkout with no commit is refused
#   DOCKER              docker binary, default docker.
#
# Flags:
#   --dry-run           print each command and do not call docker; the token stays redacted.
#   -h, --help          show this usage.
#
# Requirements: bash, git for the default tag, and docker for a real push.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-0}"
}

dry_run=0
while [ "$#" -gt 0 ]; do
    case "$1" in
        --dry-run) dry_run=1; shift ;;
        -h|--help) usage 0 ;;
        *) echo "push-images: unknown option $1" >&2; usage 2 ;;
    esac
done

DOCKER=${DOCKER:-docker}
namespace=${REGISTRY_NAMESPACE:-aienabledrma}
host=${REGISTRY_HOST:-}
host=${host%/}

if [ -z "$host" ]; then
    echo "push-images: REGISTRY_HOST is not set." >&2
    exit 2
fi

case "$host" in
    *://*)
        echo "push-images: REGISTRY_HOST must be a host name, not a URL." >&2
        exit 2
        ;;
esac

if ! [[ "$namespace" =~ ^[A-Za-z0-9._/-]+$ ]]; then
    echo "push-images: REGISTRY_NAMESPACE has characters a repository name cannot contain." >&2
    exit 2
fi

revision=${GIT_REVISION:-}
if [ -z "$revision" ]; then
    if ! revision=$(git rev-parse --verify HEAD 2>/dev/null); then
        echo "push-images: git cannot name this checkout's commit; set GIT_REVISION=<sha>." >&2
        exit 2
    fi
fi

if [ "$dry_run" = 0 ]; then
    if [ -z "${REGISTRY_USER:-}" ]; then
        echo "push-images: REGISTRY_USER is not set." >&2
        exit 2
    fi

    if [ -z "${REGISTRY_TOKEN:-}" ]; then
        echo "push-images: REGISTRY_TOKEN is not set." >&2
        exit 2
    fi

    if ! command -v "$DOCKER" >/dev/null 2>&1; then
        echo "push-images: $DOCKER is required." >&2
        exit 2
    fi
fi

images=(rma-web rma-mcp rma-rag rma-dbadmin)
dockerfiles=(
    src/AIEnabledRma.Web/Dockerfile
    src/AIEnabledRma.Mcp/Dockerfile
    src/AIEnabledRma.Rag/Dockerfile
    tools/DbAdmin/Dockerfile
)

for dockerfile in "${dockerfiles[@]}"; do
    if [ ! -f "$dockerfile" ]; then
        echo "push-images: missing Dockerfile $dockerfile." >&2
        exit 2
    fi
done

run() {
    if [ "$dry_run" = 1 ]; then
        printf '+'
        printf ' %q' "$@"
        printf '\n'
    else
        "$@"
    fi
}

if [ "$dry_run" = 1 ]; then
    printf "+ printf '%%s' '<redacted>' | docker login %q -u %q --password-stdin\n" \
        "$host" "${REGISTRY_USER:-<registry-user>}"
else
    printf '%s' "$REGISTRY_TOKEN" | "$DOCKER" login "$host" -u "$REGISTRY_USER" --password-stdin >/dev/null
fi

for index in "${!images[@]}"; do
    name=${images[$index]}
    dockerfile=${dockerfiles[$index]}
    local_tag="$name:$revision"
    remote_tag="$host/$namespace/$name:$revision"

    run "$DOCKER" build \
        --build-arg "GIT_REVISION=$revision" \
        -f "$dockerfile" \
        -t "$local_tag" \
        .
    run "$DOCKER" tag "$local_tag" "$remote_tag"
done

for name in "${images[@]}"; do
    run "$DOCKER" push "$host/$namespace/$name:$revision"
done

if [ "$dry_run" = 1 ]; then
    echo "push-images: dry run, nothing was built, logged in or pushed."
else
    echo "push-images: pushed ${#images[@]} image(s) tagged $revision to $host/$namespace."
fi
