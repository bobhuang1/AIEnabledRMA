#!/usr/bin/env bash
# Put the previous release's images back, then start the pack without building anything.
#
#   scripts/prod-rollback.sh              # re-tag the previous release and `up -d --no-build`
#   DRY_RUN=1 scripts/prod-rollback.sh    # say what it would do; change nothing
#
# A rollback is two facts: the image ids the previous release ran, and the references compose looks
# up. deploy/releases.log holds both (scripts/prod-release.sh writes it), so this re-tags each id
# onto the reference it came from and starts the pack from those images. Nothing is built, so a
# rollback takes as long as a restart and cannot fail on a feed, a changed lock file or a commit
# that no longer compiles - the three ways a rebuild fails exactly when it is needed.
#
# It refuses, with exit 3 and nothing changed, when:
#   - there is no record, or fewer than two releases in it, so there is nothing to go back to;
#   - the previous line does not name web, mcp and rag, so it is not a release;
#   - an image it names is no longer on this host. A rollback restores images, not source, and
#     `docker image prune` is what removes one.
#
# On success the record gets one more line, naming the release now live and marked
# rollback-of=<the one just left>, so the log says what is deployed rather than what was intended.
#
# Environment:
#   PROD_ENV_FILE      the env file scripts/prod-up.sh uses (default prod.env)
#   RMA_RELEASES_FILE  where the record lives (default deploy/releases.log)
#   DRY_RUN            1 reads the record and checks the images, then prints the commands
#   DOCKER             the docker binary to call (default docker); the tests pass `true` or `false`
#                      to answer the image check, so the decision can be exercised without a host
#
# Requirements: docker with the compose plugin, a started pack, and a recorded release.
set -euo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$ROOT"

DOCKER=${DOCKER:-docker}
RELEASES=${RMA_RELEASES_FILE:-deploy/releases.log}
ENV_FILE=${PROD_ENV_FILE:-prod.env}
DRY_RUN=${DRY_RUN:-0}

command -v "$DOCKER" >/dev/null 2>&1 || { echo "prod-rollback: $DOCKER is required" >&2; exit 2; }

if [ ! -f "$RELEASES" ]; then
    echo "prod-rollback: no $RELEASES, so no release was ever recorded." >&2
    echo "               scripts/prod-release.sh deploys the pack and writes the record." >&2
    exit 3
fi

mapfile -t releases < <(grep -v '^[[:space:]]*$' "$RELEASES")
count=${#releases[@]}

if [ "$count" -lt 2 ]; then
    echo "prod-rollback: $RELEASES holds $count release(s); a rollback needs the one before the running one." >&2
    echo "               Nothing was changed. scripts/prod-release.sh records a release." >&2
    exit 3
fi

current=${releases[$((count - 1))]}
previous=${releases[$((count - 2))]}

current_rev=${current#*$'\t'}
current_rev=${current_rev%%$'\t'*}
previous_rev=${previous#*$'\t'}
previous_rev=${previous_rev%%$'\t'*}
previous_entries=${previous#*$'\t'}
previous_entries=${previous_entries#*$'\t'}

WEB_REF=""; WEB_ID=""; MCP_REF=""; MCP_ID=""; RAG_REF=""; RAG_ID=""
for token in $previous_entries; do
    case $token in
        web=*) value=${token#web=}; WEB_ID=${value##*=}; WEB_REF=${value%=*} ;;
        mcp=*) value=${token#mcp=}; MCP_ID=${value##*=}; MCP_REF=${value%=*} ;;
        rag=*) value=${token#rag=}; RAG_ID=${value##*=}; RAG_REF=${value%=*} ;;
        *) ;;  # rollback-of= and anything a later format adds; it does not name an image
    esac
done

missing=""
[ -n "$WEB_REF" ] && [ -n "$WEB_ID" ] || missing="$missing web"
[ -n "$MCP_REF" ] && [ -n "$MCP_ID" ] || missing="$missing mcp"
[ -n "$RAG_REF" ] && [ -n "$RAG_ID" ] || missing="$missing rag"

if [ -n "$missing" ]; then
    echo "prod-rollback: the release before the running one does not name${missing}." >&2
    echo "               A line that names part of the pack is not a release, and moving part of a" >&2
    echo "               pack is worse than moving none. Nothing was changed." >&2
    exit 3
fi

check_image() {
    local service=$1 id=$2

    if ! "$DOCKER" image inspect "$id" >/dev/null 2>&1; then
        echo "prod-rollback: $service's image from release $previous_rev ($id) is not on this host." >&2
        echo "               A rollback puts back an image, not a source tree; a pruned image cannot" >&2
        echo "               be put back. Nothing was changed." >&2
        exit 3
    fi
}

# Every check first, then every tag: a refusal halfway through the loop would leave the pack with
# one service's tag moved and nothing started, which is the state this script exists to avoid.
check_image web "$WEB_ID"
check_image mcp "$MCP_ID"
check_image rag "$RAG_ID"

apply() {
    local service=$1 reference=$2 id=$3

    if [ "$DRY_RUN" = 1 ]; then
        printf 'would run  %s tag %s %s\n' "$DOCKER" "$id" "$reference"
    else
        "$DOCKER" tag "$id" "$reference"
        printf 'tagged     %s %s -> %s\n' "$service" "$id" "$reference"
    fi
}

echo "prod-rollback: $previous_rev was the release before $current_rev; putting its images back."
apply web "$WEB_REF" "$WEB_ID"
apply mcp "$MCP_REF" "$MCP_ID"
apply rag "$RAG_REF" "$RAG_ID"

if [ "$DRY_RUN" = 1 ]; then
    printf 'would run  ./scripts/prod-up.sh up -d --no-build\n'
    echo "  (dry run: nothing was tagged, started or recorded)"
    exit 0
fi

./scripts/prod-up.sh up -d --no-build

stamp=$(date -u +%Y-%m-%dT%H:%M:%SZ)
printf '%s\t%s\tweb=%s=%s mcp=%s=%s rag=%s=%s\trollback-of=%s\n' \
    "$stamp" "$previous_rev" \
    "$WEB_REF" "$WEB_ID" "$MCP_REF" "$MCP_ID" "$RAG_REF" "$RAG_ID" \
    "$current_rev" >> "$RELEASES"

echo "prod-rollback: $previous_rev is live; the rollback is recorded in $RELEASES."
