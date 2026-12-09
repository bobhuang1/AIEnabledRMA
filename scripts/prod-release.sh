#!/usr/bin/env bash
# Deploy the pack, then write down the images it is running.
#
#   scripts/prod-release.sh            # deploy this checkout, then record it
#   scripts/prod-release.sh record     # record the pack that is already running
#
# A release is a record of images, not of a checkout. `scripts/prod-rollback.sh` needs the image
# ids to put the previous ones back, and an image id is the only name that still points at the same
# bytes after a rebuild has reused the tag. The commit comes from the image label
# (org.opencontainers.image.revision), because that is what the running container carries: the
# checkout moves on, and a record that named the checkout would then describe a build that was
# never deployed.
#
# One line per release in deploy/releases.log (RMA_RELEASES_FILE overrides), tab separated:
#
#   <UTC time> <commit> web=<image reference>=<image id> mcp=... rag=...
#
# A line is refused rather than half written: every one of web, mcp and rag must be running, must
# carry a revision, and must carry the same revision. A record that names two commits is not a
# release anybody can roll back to.
#
# Environment:
#   PROD_ENV_FILE      the env file scripts/prod-up.sh uses (default prod.env)
#   RMA_RELEASES_FILE  where the record lives (default deploy/releases.log, ignored by git)
#   DOCKER             the docker binary to call (default docker)
#
# Requirements: docker with the compose plugin, and a started pack.
set -euo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$ROOT"

DOCKER=${DOCKER:-docker}
RELEASES=${RMA_RELEASES_FILE:-deploy/releases.log}
ENV_FILE=${PROD_ENV_FILE:-prod.env}
action=${1:-deploy}

case $action in
    deploy|record) ;;
    *)
        echo "prod-release: usage: scripts/prod-release.sh [record]" >&2
        exit 2
        ;;
esac

command -v "$DOCKER" >/dev/null 2>&1 || { echo "prod-release: $DOCKER is required" >&2; exit 2; }

# The deploy is prod-up.sh's, not a copy of it: that script resolves the commit and refuses a
# checkout git cannot name, so the images a release records were built by the documented path.
if [ "$action" = deploy ]; then
    ./scripts/prod-up.sh
fi

compose() { "$DOCKER" compose -f docker-compose.prod.yml --env-file "$ENV_FILE" "$@"; }

entries=""
revision=""
for service in web mcp rag; do
    container=$(compose ps -q "$service" 2>/dev/null || true)

    if [ -z "$container" ]; then
        echo "prod-release: the pack is not running $service, so nothing was recorded." >&2
        echo "               Start it with scripts/prod-release.sh, then record." >&2
        exit 1
    fi

    reference=$("$DOCKER" inspect --format '{{.Config.Image}}' "$container")
    id=$("$DOCKER" inspect --format '{{.Image}}' "$container")
    label=$("$DOCKER" inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$container" 2>/dev/null || true)

    if [ -z "$label" ] || [ "$label" = unknown ]; then
        echo "prod-release: $service carries no commit, so the running pack cannot be named." >&2
        echo "               Deploy with scripts/prod-up.sh, which passes the checkout's commit." >&2
        exit 1
    fi

    if [ -z "$revision" ]; then
        revision=$label
    elif [ "$revision" != "$label" ]; then
        echo "prod-release: $service runs $label and the rest of the pack runs $revision." >&2
        echo "               A pack of two commits is not a release, and rolling it back would move half." >&2
        exit 1
    fi

    entries="$entries $service=$reference=$id"
done

stamp=$(date -u +%Y-%m-%dT%H:%M:%SZ)
mkdir -p "$(dirname "$RELEASES")"
printf '%s\t%s\t%s\n' "$stamp" "$revision" "${entries# }" >> "$RELEASES"

echo "prod-release: recorded $revision in $RELEASES"
for entry in $entries; do
    printf '  %s\n' "$entry"
done
echo "  scripts/prod-rollback.sh puts the release before this one back."
