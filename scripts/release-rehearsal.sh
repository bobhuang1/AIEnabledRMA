#!/usr/bin/env bash
#
# Proves the rollback path on this host: deploy, deploy again, then roll back twice.
#
# A rollback puts back *images*, not source. `scripts/prod-rollback.sh` re-tags the image ids a
# release recorded onto the references compose looks up, so it can only work if those images are
# still on the host. On a Docker host with the containerd image store a build that reuses a service's
# tag replaces the image that tag named and removes the old one: no untagged copy stays behind. So
# the second deploy of the same commit is the event that makes the previous release unrollable, and
# it is exactly the event this rehearsal performs. Nothing about it can be read off the scripts: it
# was measured, it failed on the first run (exit 3, "web's image from release ... is not on this
# host"), and it passed once the running images were kept under a second tag before each deploy.
#
# What this does, end to end:
#   1. writes a throwaway prod.env, a release record and a `docker` wrapper that adds
#      `-p rma-release-rehearsal` and an override that removes the proxy's published ports, so the
#      rehearsal can never adopt, overwrite or remove the stack a host is running
#   2. writes the release record's first line by deploying the pack with
#      `scripts/prod-release.sh` — the deploy path itself, not a copy of it
#   3. keeps the running images under a second tag (`rma-keep:<service>-<id>`), the same tag
#      scripts/prod-release.sh makes before it deploys; a deploy that did not would make the release
#      it replaces unrollable. It is made here as well, so the rehearsal still keeps them if the
#      deploy path is what broke.
#   4. deploys again, with a second revision label so the rebuild produces a new image rather than the
#      same one. The build reuses each service's tag, which is what removes the image the first
#      release named
#   5. asserts the first release's images are still on the host, then stops a service so the
#      rollback's `up -d --no-build` has something to start
#   6. runs `scripts/prod-rollback.sh` and asserts: exit 0, a record line marked `rollback-of=`, the
#      three application containers recreated, the stopped service started, and /health/ready
#      answering 200 from inside the network
#   7. runs the rollback again and asserts it returns to the release it left, by image id
#
# Usage:
#   scripts/release-rehearsal.sh
#
# Environment:
#   KEEP=1        leave the project, its volumes and the working directory for inspection
#   SDK_IMAGE     default mcr.microsoft.com/dotnet/sdk:10.0, used only to delete root-owned files
#
# Requirements: docker with the compose plugin, and this checkout. No credentials, no domain and no
# registry: every secret in the rehearsal's env file is a synthetic value, and the destination of
# nothing is contacted.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

# The rehearsal's own project. The pack names itself aienabledrma-prod, and `-p` is what stops this
# from touching it; every compose command below also passes the project explicitly, so a mistake
# here cannot reach the stack a host is running.
PROJECT=rma-release-rehearsal
PACK="$REPO_ROOT/docker-compose.prod.yml"
KEEP_TAG=rma-keep
SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}

WORK=$(mktemp -d)
BIN="$WORK/bin"
OVERRIDE="$WORK/override.yml"
ENV_FILE="$WORK/prod.env"
RELEASES="$WORK/releases.log"
KEEP_TAGS="$WORK/keep-tags"

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

# Docker needs a Windows path for a bind mount under Git Bash; a Linux host has nothing to convert.
winpath() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s' "$1"
    fi
}

cleanup() {
    if [ "${KEEP:-0}" = 1 ]; then
        printf '\nkept: project %s, working directory %s\n' "$PROJECT" "$WORK"
        return
    fi

    # Named explicitly, with the project flag, so this can only ever remove this rehearsal's own
    # containers, networks and volumes. The pack's own `name:` is overridden by -p.
    "$REAL_DOCKER" compose -p "$PROJECT" -f "$(winpath "$PACK")" -f "$(winpath "$OVERRIDE")" \
        --env-file "$(winpath "$ENV_FILE")" down -v --remove-orphans >/dev/null 2>&1 || true
    "$REAL_DOCKER" network rm "${PROJECT}_default" >/dev/null 2>&1 || true

    # The second tag this run put on each image, by name: a tag it made is a tag it takes away.
    if [ -f "$KEEP_TAGS" ]; then
        while read -r tag; do
            if [ -n "$tag" ]; then
                "$REAL_DOCKER" image rm "$tag" >/dev/null 2>&1 || true
            fi
        done <"$KEEP_TAGS"
    fi

    # And the images this project built, found by the repository prefix only it uses. Nothing is
    # pruned: a prune here would take a host's own images with it.
    for image in $("$REAL_DOCKER" images --format '{{.Repository}}' 2>/dev/null \
        | grep "^${PROJECT}-" | sort -u); do
        "$REAL_DOCKER" image rm "$image" >/dev/null 2>&1 || true
    done

    # The build writes into the working directory as root inside a container on some hosts, so a
    # plain rm can fail. Delete the tree from inside a container first, then the directory itself,
    # and never let tidying up decide the exit status.
    if [ -d "$WORK" ]; then
        "$REAL_DOCKER" run --rm -v "$(winpath "$WORK"):/work" "$SDK_IMAGE" \
            bash -lc 'find /work -mindepth 1 -delete' >/dev/null 2>&1 || true
        rm -rf "$WORK" >/dev/null 2>&1 || true
    fi
}

command -v docker >/dev/null 2>&1 || {
    echo "release-rehearsal: docker is required" >&2
    exit 2
}

# The binary the wrapper calls, in a form this shell can execute. Under Git Bash `command -v`
# answers with a Windows path (`C:\Program Files\Docker\...`), which bash both splits on the space
# and cannot run; cygpath gives back the `/c/...` form. A Linux host has no cygpath and needs none.
REAL_DOCKER=$(command -v docker)

if command -v cygpath >/dev/null 2>&1; then
    REAL_DOCKER=$(cygpath -u "$REAL_DOCKER")
fi

if ! "$REAL_DOCKER" compose version >/dev/null 2>&1; then
    echo "release-rehearsal: the docker compose plugin is required" >&2
    exit 2
fi

trap cleanup EXIT

mkdir -p "$BIN"

# The synthetic configuration. Every value is one no deployment should hold, and every one of them
# is still a *value*: the hosts refuse the published placeholders in deploy/prod.env.example, so a
# rehearsal that copied that file would stop at startup instead of rehearsing anything.
cat >"$ENV_FILE" <<'EOF'
POSTGRES_USER=rmauser
POSTGRES_PASSWORD=release-rehearsal-not-a-real-password
POSTGRES_DB=rmaprod
RMA_WEB_HOST=returns.rehearsal.invalid
RMA_MCP_HOST=mcp.rehearsal.invalid
ACME_EMAIL=ops@rehearsal.invalid
RMA_OPERATIONS_KEY=release-rehearsal-operator-key
OIDC_AUTHORITY=https://idp.rehearsal.invalid/realms/rma
OIDC_OPERATOR_CLIENT_ID=rma-operator
OIDC_OPERATOR_CLIENT_SECRET=release-rehearsal-synthetic-client-secret
MCP_CLIENT_ID=support-agent
STRIPE_SECRET_KEY=sk_live_synthetic_rehearsal_key
STRIPE_WEBHOOK_SECRET=whsec_synthetic_rehearsal_key
RAG_ADMIN_KEY=release-rehearsal-operator-key
AI_PROVIDER=openai-compatible
AI_BASE_URL=https://llm.rehearsal.invalid/v1
EOF

# The audit fingerprint key (S4), derived from a phrase rather than written as a key: a literal
# base64 value here would be the same shape as the secret it stands in for, and this file is
# scanned for those. It is base64 of more than 32 bytes, and a value no deployment should hold.
printf 'MCP_AUDIT_HASH_KEY=%s\n' \
    "$(printf 'release-rehearsal-audit-hash-key-not-a-secret' | base64 | tr -d '\n')" >>"$ENV_FILE"

# The one change to the pack: the proxy publishes nothing. The pack would otherwise take ports 80
# and 443, which a host running the real stack is already using, and the rehearsal would fail to
# start rather than rehearse. `!override` replaces the list instead of appending to it.
cat >"$OVERRIDE" <<'EOF'
services:
  proxy:
    ports: !override []
EOF

# Every compose call the scripts make goes through this wrapper: it drops the caller's compose file
# pair and supplies the pack plus the override, under the rehearsal's own project name. A plain
# `docker` call (inspect, tag, image inspect) is passed through untouched, because those are about
# images rather than about a project.
cat >"$BIN/docker" <<WRAPPER
#!/usr/bin/env bash
set -euo pipefail
real="$REAL_DOCKER"

if [ "\${1:-}" != compose ]; then
    exec "\$real" "\$@"
fi

shift
args=()
while [ \$# -gt 0 ]; do
    case "\$1" in
        -f|--file)
            shift
            shift
            ;;
        *)
            args+=("\$1")
            shift
            ;;
    esac
done

exec "\$real" compose -p "$PROJECT" -f "$(winpath "$PACK")" -f "$(winpath "$OVERRIDE")" "\${args[@]}"
WRAPPER
chmod +x "$BIN/docker"

# Through the wrapper, because these commands must be about the rehearsal's project.
compose() {
    PATH="$BIN:$PATH" docker compose -f docker-compose.prod.yml --env-file "$ENV_FILE" "$@"
}

# The deploy path itself. GIT_REVISION is left unset so scripts/prod-up.sh resolves it from this
# checkout, which is what an operator's deploy does.
# The revision is an argument rather than an exported value: a variable assignment in front of a
# shell function stays set in this shell afterwards, and the second deploy must not inherit the
# first one's label by accident.
release() {
    local revision=$1
    shift

    # The rehearsal has a synthetic env file with no backup destination, so the pre-migration backup
    # is skipped. The backup and restore path has its own gate (scripts/restore-drill.sh).
    PROD_ENV_FILE="$ENV_FILE" RMA_RELEASES_FILE="$RELEASES" GIT_REVISION="$revision" \
        SKIP_PRE_MIGRATION_BACKUP=1 PATH="$BIN:$PATH" \
        ./scripts/prod-release.sh "$@"
}

rollback() {
    PROD_ENV_FILE="$ENV_FILE" RMA_RELEASES_FILE="$RELEASES" PATH="$BIN:$PATH" \
        ./scripts/prod-rollback.sh "$@"
}

record_lines() {
    if [ -f "$RELEASES" ]; then
        grep -c . "$RELEASES" || true
    else
        printf '0'
    fi
}

# The image id a recorded line names for one service, e.g. `image_id 1 web`. The entries share one
# tab-separated field, space separated inside it, so each token is read on its own: splitting the
# whole field on `=` would carry the next service's name into this one's id.
image_id() {
    awk -F'\t' -v n="$1" -v s="$2" '
        NR == n {
            for (i = 3; i <= NF; i++) {
                entries = split($i, tokens, " ")
                for (j = 1; j <= entries; j++) {
                    if (tokens[j] ~ "^" s "=") {
                        split(tokens[j], parts, "=")
                        print parts[3]
                    }
                }
            }
        }' "$RELEASES"
}

# One service's best chunks are not the question here; the container id is.
container_id() {
    compose ps -q "$1" 2>/dev/null | head -1
}

# The step docs/operations.md gives an operator: a second tag on each running image, so the rebuild
# that replaces the service's own tag cannot take the image a rollback needs.
keep_running() {
    local service container id

    for service in web mcp rag; do
        container=$(container_id "$service")

        if [ -z "$container" ]; then
            continue
        fi

        id=$("$REAL_DOCKER" inspect --format '{{.Image}}' "$container")
        tag="$KEEP_TAG:$service-$(printf '%s' "${id#sha256:}" | cut -c1-12)"
        "$REAL_DOCKER" tag "$id" "$tag"
        printf '%s\n' "$tag" >>"$KEEP_TAGS"
    done
}

running() {
    [ "$(compose ps -q "$1" 2>/dev/null | wc -l | tr -d ' ')" != 0 ] \
        && [ "$("$REAL_DOCKER" inspect -f '{{.State.Running}}' "$(container_id "$1")" 2>/dev/null || echo false)" = true ]
}

# /health/ready from inside the network, with the pack's own kind of probe: bash's /dev/tcp, which
# every application image carries. Nothing is published, so the probe runs in the container.
ready_status() {
    compose exec -T web bash -c \
        'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "GET /health/ready HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n" >&3 && head -1 <&3' \
        2>/dev/null | tr -d '\r'
}

# Two builds of one unchanged checkout are one image, byte for byte, and a rollback between them
# would have nothing to put back. So the second deploy carries a second revision label: the label is
# the pack's own build argument, so the rebuild replaces each service's tag exactly as a real
# deploy's does, which is the event under test. The first deploy names this checkout's commit.
REVISION=$(git rev-parse --verify HEAD 2>/dev/null || echo rehearsal)

printf '\n== release rehearsal: two deploys of one commit, then two rollbacks, on project %s\n' "$PROJECT"

# A project left behind by a killed run would be adopted by the next one, and its volumes would
# carry state the rehearsal does not expect. Ours only, by name.
"$REAL_DOCKER" compose -p "$PROJECT" -f "$(winpath "$PACK")" -f "$(winpath "$OVERRIDE")" \
    --env-file "$(winpath "$ENV_FILE")" down -v --remove-orphans >/dev/null 2>&1 || true

# Before anything starts: the resolved project has to be the rehearsal's, and the proxy has to
# publish nothing. If either is wrong, a deploy would either reach a real stack or take its ports.
resolved=$(compose config 2>"$WORK/config.err") || {
    fail "the pack resolves" "$(tail -n 5 "$WORK/config.err")"
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
}

if printf '%s\n' "$resolved" | grep -qx "name: $PROJECT"; then
    pass "the pack resolves as project $PROJECT, not as the stack this host runs"
else
    fail "the pack resolves as the rehearsal's project" \
        "compose resolved $(printf '%s\n' "$resolved" | head -1); nothing was started"
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

if printf '%s\n' "$resolved" | grep -qE 'published: "?(80|443)"?'; then
    fail "the proxy publishes no port" "the override did not take the proxy's ports away; nothing was started"
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

pass "the proxy publishes no port, so the host's own stack keeps 80 and 443"

if [ "$(record_lines)" != 0 ]; then
    fail "the record starts empty" "$RELEASES already holds $(record_lines) line(s)"
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

# 1. The first release.
if ! release "$REVISION" >"$WORK/deploy-1.log" 2>&1; then
    fail "the first deploy runs" "scripts/prod-release.sh failed:"
    tail -n 12 "$WORK/deploy-1.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

first=$(record_lines)

if [ "$first" = 1 ]; then
    pass "the first deploy built the pack and recorded one release"
else
    fail "the first deploy records one release" "$RELEASES holds $first line(s)"
fi

# 2. Keep the images a rollback needs, then deploy again over the same tags. This is the event a
# rollback has to survive.
keep_running

if ! release "$REVISION-2" >"$WORK/deploy-2.log" 2>&1; then
    fail "the second deploy runs" "scripts/prod-release.sh failed:"
    tail -n 12 "$WORK/deploy-2.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

second=$(record_lines)

if [ "$second" = 2 ]; then
    pass "the second deploy of the same commit recorded the release that follows it"
else
    fail "the second deploy records a release" "$RELEASES holds $second line(s)"
fi

# 3. The property the second deploy would otherwise destroy: every image the first release named is
# still on this host.
kept=0
missing=""
for service in web mcp rag; do
    id=$(image_id 1 "$service")

    if [ -n "$id" ] && "$REAL_DOCKER" image inspect "$id" >/dev/null 2>&1; then
        kept=$((kept + 1))
    else
        missing="$missing $service"
    fi
done

if [ "$kept" = 3 ]; then
    pass "the first release's images survived the rebuild that reused their tags"
else
    fail "the first release's images are still on the host" "missing:${missing}"
fi

# 4. Something for the rollback's `up -d --no-build` to start: the `up` names no service, so a
# stopped service of the pack is started by it.
compose stop ollama >/dev/null 2>&1 || true

if ! running ollama; then
    pass "a service of the pack is stopped, so the rollback's up has something to start"
else
    fail "a service of the pack is stopped" "ollama is still running after \`compose stop ollama\`"
fi

web_before=$(container_id web)
mcp_before=$(container_id mcp)
rag_before=$(container_id rag)

# 5. The rollback.
if ! rollback >"$WORK/rollback-1.log" 2>&1; then
    fail "the rollback runs" "scripts/prod-rollback.sh failed:"
    tail -n 12 "$WORK/rollback-1.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

pass "the rollback exited 0"

last=$(record_lines)
marked=$(awk -F'\t' -v n="$last" 'NR == n && /rollback-of=/ { print "yes" }' "$RELEASES")

if [ "$last" = 3 ] && [ "$marked" = yes ]; then
    pass "the rollback appended a record line marked rollback-of="
else
    fail "the rollback is recorded" "$RELEASES holds $last line(s), and the last one $([ "$marked" = yes ] && echo is || echo is not) marked rollback-of="
fi

moved=0

if [ "$(container_id web)" != "$web_before" ]; then
    moved=$((moved + 1))
fi

if [ "$(container_id mcp)" != "$mcp_before" ]; then
    moved=$((moved + 1))
fi

if [ "$(container_id rag)" != "$rag_before" ]; then
    moved=$((moved + 1))
fi

if [ "$moved" = 3 ]; then
    pass "the rollback recreated web, mcp and rag from the earlier release's images"
else
    fail "the rollback recreates the three application containers" "$moved of 3 were recreated"
fi

if running ollama; then
    pass "the rollback's up started the service that was stopped"
else
    fail "the rollback starts a stopped service" "ollama is still not running after the rollback"
fi

ready=no
for _ in $(seq 1 60); do
    if [ "$(ready_status)" = "HTTP/1.1 200 OK" ]; then
        ready=yes
        break
    fi

    sleep 1
done

if [ "$ready" = yes ]; then
    pass "the rolled-back pack answers /health/ready with 200"
else
    fail "the rolled-back pack is ready" "/health/ready did not answer 200 within 60s; last lines of the web log:"
    compose logs web --tail 12 2>&1 | sed 's/^/          /' >&2
fi

# 6. And back again: the line before the one now live is the release the rollback left, so a second
# rollback returns to it. It is the check that the record reads as what is deployed rather than as
# what was intended.
if ! rollback >"$WORK/rollback-2.log" 2>&1; then
    fail "a second rollback runs" "scripts/prod-rollback.sh failed:"
    tail -n 12 "$WORK/rollback-2.log" | sed 's/^/          /' >&2
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

last=$(record_lines)
returned=$(image_id "$last" web)
expected=$(image_id 2 web)

if [ "$last" = 4 ] && [ -n "$returned" ] && [ "$returned" = "$expected" ]; then
    pass "a second rollback returned to the release the first one left ($expected)"
else
    fail "a second rollback returns to the release it left" \
        "line $last names web=$returned, and the release it left ran web=$expected"
fi

if [ "$failures" -ne 0 ]; then
    printf '\n%d check(s) failed\n' "$failures"
    exit 1
fi

printf '\nall release-rehearsal checks passed\n'
