#!/usr/bin/env bash
#
# Runs the local gates CI runs, in the order CI runs them, from a checkout.
#
# CI is the authority, but its logs need an authenticated request, and this repository's runs failed
# at the build step with nothing readable behind the annotation. Running the same commands here
# answers the same question without a token, which is also how every failure mode quoted in plan.md
# and docs/mcp.md was measured in the first place.
#
# Usage:
#   scripts/verify-all.sh                # all gates, build-and-test first
#   scripts/verify-all.sh suite auth     # a subset, in the order given
#   scripts/verify-all.sh restore        # the backup drill: dump, restore, migrate, read back
#   scripts/verify-all.sh image-scan     # build four images, scan for CVEs, write CycloneDX SBOMs
#   scripts/verify-all.sh secrets        # gitleaks over every commit and ref in this checkout
#   scripts/verify-all.sh release        # deploy twice, roll back twice, check what the rollback promised
#
# `restore` publishes DbAdmin and moves a dump through two containers, which is minutes rather than
# seconds. It belongs in the set anyway. Migrations here are forward-only and `reset --force` drops
# the database, so a dump that cannot be restored into a scratch one is the failure with no other
# way back — and a drill nobody runs on every change is a claim about the last time somebody
# remembered to. `image-scan`, `secrets` and `release` are the other jobs branch protection
# requires on a pull request, so a clean local run covers the same checks a merge waits for.
#
# Environment:
#   VERIFY_ALL_LOG  file that receives a copy of the output (default a new dated file under
#                   artifacts/, which is ignored by git)
#   SDK_IMAGE  container the suite runs in (default mcr.microsoft.com/dotnet/sdk:10.0). There is no
#              host dotnet on the machines this was written on, and a pinned SDK container is also a
#              statement about which SDK the gate is about. CI installs whatever "10.0.x" resolves
#              to, so a difference between the two is a real thing to look at, not noise.
#   PG_IMAGE   default pgvector/pgvector:pg16 (PostgreSQL 16 with pgvector, for the knowledge-store suites)
#   RMA_GATE_SHARDS  test processes the suite runs at once. Default: 4 when Docker reports at least
#              4 CPUs and 4 GiB of memory, else 1. Set 1 to run serially, or any positive integer
#              to force that many. Splits the classes with scripts/test-shard.sh and
#              scripts/test-shard-weights.tsv, the same split CI uses across jobs, inside one
#              container. Each shard gets its own PostgreSQL server container, as each CI shard
#              gets its own service container, and each test class owns its own databases, so the
#              shards share no state; a failed shard fails the gate.
#   RMA_VERIFY_ALL_LOCK  lock folder; default /tmp/rma-verify-all.lock. The default is
#              host-wide, not per checkout, because the container names are host-wide too. A
#              different value adds a hash suffix to the container and network names, so runs
#              with different lock folders do not share or remove each other's containers.
#   GITLEAKS_IMAGE  the secret scanner, pinned by digest; keep it in step with .github/workflows/secrets.yml
#
# Requirements: docker; auth and images need what their own scripts need.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"
# shellcheck source=scripts/validation-lib.sh
. "$REPO_ROOT/scripts/validation-lib.sh"
# shellcheck source=scripts/gate-lock-lib.sh
. "$REPO_ROOT/scripts/gate-lock-lib.sh"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
PG_IMAGE=${PG_IMAGE:-pgvector/pgvector:pg16}
GITLEAKS_IMAGE=${GITLEAKS_IMAGE:-zricethezav/gitleaks@sha256:cdbb7c955abce02001a9f6c9f602fb195b7fadc1e812065883f695d1eeaba854}

SUITE_DIR=""
# The container and network names are shared by every checkout on this machine, so the lock is
# host-wide too, not per checkout, and does not follow TMPDIR. RMA_VERIFY_ALL_LOCK lets a test
# point it at a throwaway folder; a different lock folder also gets its own container and network
# names, so two runs with different lock values cannot remove each other's containers.
DEFAULT_LOCK_DIR=/tmp/rma-verify-all.lock
LOCK_DIR=${RMA_VERIFY_ALL_LOCK:-$DEFAULT_LOCK_DIR}
lock_scope=""
if [ "$LOCK_DIR" != "$DEFAULT_LOCK_DIR" ]; then
    lock_scope="-$(gate_lock_name_suffix "$LOCK_DIR")"
fi
SUITE_NETWORK="rma-verify-all$lock_scope"
SUITE_DB="rma-verify-all-pg$lock_scope"

START_SECONDS=$SECONDS

# One gate run per machine: each run creates the fixed container and network names, so a second
# run would remove the first run's database containers. scripts/gate-lock-lib.sh owns the lock.
gate_acquire_lock "$LOCK_DIR"

LOG_PATH=${VERIFY_ALL_LOG:-$REPO_ROOT/artifacts/verify-all-$(date -u +%Y%m%dT%H%M%SZ)-$$.log}
mkdir -p "$(dirname "$LOG_PATH")" 2>/dev/null || true
exec > >(tee "$LOG_PATH") 2>&1
LOG_TEE_PID=$!

# Host load is recorded with each step: a browser or publish timeout under CPU contention reads as a
# code failure in the log, and the load beside it is what tells the two apart.
host_load() {
    if [ -r /proc/loadavg ]; then
        awk '{print $1}' /proc/loadavg
    elif command -v powershell.exe >/dev/null 2>&1; then
        powershell.exe -NoProfile -Command '(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average' 2>/dev/null | tr -d '\r'
    elif command -v sysctl >/dev/null 2>&1; then
        sysctl -n vm.loadavg 2>/dev/null | awk '{print $2}'
    else
        printf 'unknown'
    fi
}

STEP_STARTED=""
step() {
    if [ -n "$STEP_STARTED" ]; then
        printf 'previous step time: %s s\n' "$((SECONDS - STEP_STARTED))"
    fi
    STEP_STARTED=$SECONDS
    printf '\n== %s\n' "$1"
    printf '   host load: %s\n' "$(host_load)"
}

fail() { printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2; exit 1; }

# docker.exe reads host paths rather than the shell's /c/... form.
hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

# Remove every shard database container, including one a killed run left behind, so a later run
# with fewer shards does not keep old containers around.
remove_shard_databases() {
    command -v docker >/dev/null 2>&1 || return 0
    local names
    names=$(docker ps -a --format '{{.Names}}' 2>/dev/null | grep -E "^${SUITE_DB}-[0-9]+$" || true)
    if [ -n "$names" ]; then
        # Word splitting is intended: each name is one container.
        # shellcheck disable=SC2086
        docker rm -f $names >/dev/null 2>&1 || true
    fi
}

cleanup() {
    # The trap runs on every exit, including a failed gate. It must report the gate's status
    # rather than its own: a failed removal here once turned a passing suite into a failure.
    local status=$?
    trap - EXIT

    remove_shard_databases
    docker rm -f "$SUITE_DB" >/dev/null 2>&1 || true
    docker network rm "$SUITE_NETWORK" >/dev/null 2>&1 || true

    if [ -n "$SUITE_DIR" ] && [ -d "$SUITE_DIR" ]; then
        # The suite runs as root inside the SDK container, so the copied tree can hold files the
        # host user cannot delete. Delete the contents from inside a container when that happens,
        # and never let tidying up decide the exit status.
        if ! rm -rf "$SUITE_DIR" >/dev/null 2>&1 && command -v docker >/dev/null 2>&1; then
            docker run --rm -v "$(hostpath "$SUITE_DIR"):/work" "$SDK_IMAGE" \
                bash -lc 'find /work -mindepth 1 -delete' >/dev/null 2>&1 || true
            rm -rf "$SUITE_DIR" >/dev/null 2>&1 || true
        fi
    fi

    # The lock stays held until every container, the network and the copied tree are gone: a
    # second run that took it earlier could lose its own containers to this cleanup.
    gate_release_lock "$LOCK_DIR"

    if [ -n "$STEP_STARTED" ]; then
        printf '\nlast step time: %s s\n' "$((SECONDS - STEP_STARTED))"
    fi
    printf '\nwall time: %s s; log: %s\n' "$((SECONDS - START_SECONDS))" "$LOG_PATH"
    exec 1>&- 2>&-
    wait "$LOG_TEE_PID" 2>/dev/null || true
    exit "$status"
}

trap cleanup EXIT

# The commit and the working tree are two different facts: the suite copies the working tree, so a
# green run on an uncommitted change names the commit it was based on and not the code it tested.
step "checkout: commit, tree state and working-tree checksum"
TREE_COMMIT=$(git rev-parse --verify HEAD 2>/dev/null || printf 'none')
if [ -n "$(git status --porcelain 2>/dev/null)" ]; then
    TREE_STATE="dirty ($(git status --porcelain 2>/dev/null | wc -l | tr -d ' ') changed path(s); the gates check the working tree)"
else
    TREE_STATE=clean
fi
TREE_CHECKSUM=$(
    git ls-files -z --cached --others --exclude-standard 2>/dev/null \
        | xargs -0 sha256sum 2>/dev/null \
        | LC_ALL=C sort -k2 \
        | sha256sum \
        | cut -d' ' -f1
)
printf 'commit: %s\nstate: %s\nchecksum: %s\n' "$TREE_COMMIT" "$TREE_STATE" "${TREE_CHECKSUM:-unknown}"

# The CI build-and-test checks, in the same order where both gates run them: restore, build, the
# EF model check, the tests, the skip and "no tests ran" guards, and the dependency audit. The
# line-ending and script-mode check below runs in the checkout itself because the copy below
# leaves .git behind; CI's test-shard job runs the same script. The database the live
# fixtures need is here too: the live suites skip silently without RMA_TEST_CONNECTION, so the
# connection string and the skip check travel together — a green run that ran no database test is
# the failure this gate exists to prevent.
suite() {
    step "suite: restore, build, EF model, tests against a throwaway PostgreSQL, dependency audit"

    # The copy below leaves .git behind, so the line-ending and script-mode rules run here on the
    # checkout itself, as CI test-shard does: a CRLF script or a script that is not executable in
    # the index works on a Windows edit and fails on the Linux runner.
    step "line endings: tracked files follow the LF/CRLF rules and scripts are executable in the index"
    ./scripts/check-line-endings.sh

    command -v docker >/dev/null 2>&1 || fail "suite" "docker is required"

    # Default shard count: 4 on a Docker host with at least 4 CPUs and 4 GiB, else serial.
    # RMA_GATE_SHARDS overrides it, including RMA_GATE_SHARDS=1 to force the serial run.
    shards=${RMA_GATE_SHARDS:-}
    if [ -z "$shards" ]; then
        cpus=$(docker info --format '{{.NCPU}}' 2>/dev/null || true)
        memory=$(docker info --format '{{.MemTotal}}' 2>/dev/null || true)
        case "$cpus" in ''|*[!0-9]*) cpus=0 ;; esac
        case "$memory" in ''|*[!0-9]*) memory=0 ;; esac
        if [ "$cpus" -ge 4 ] && [ "$memory" -ge 4294967296 ]; then
            shards=4
        else
            shards=1
        fi
    fi
    if ! is_positive_integer "$shards"; then
        fail "suite" "RMA_GATE_SHARDS must be a positive integer; got '$shards'"
    fi
    printf 'suite: %s test shard(s)\n' "$shards"

    docker network create "$SUITE_NETWORK" >/dev/null 2>&1 || true
    remove_shard_databases
    docker rm -f "$SUITE_DB" >/dev/null 2>&1 || true

    # One PostgreSQL server per shard, the way CI gives each shard its own service container, so
    # one shard's database load cannot slow or disturb another.
    for index in $(seq 1 "$shards"); do
        database="$SUITE_DB-$index"
        docker run -d --name "$database" --network "$SUITE_NETWORK" \
            -e POSTGRES_USER=rmauser \
            -e POSTGRES_PASSWORD=rmapassword \
            -e POSTGRES_DB=rmadev \
            "$PG_IMAGE" >/dev/null
    done

    # The build takes long enough that the servers are usually ready, but a cold host is not
    # guaranteed: wait for every shard database to accept connections before the tests start. The
    # probe uses loopback TCP, the transport RMA_TEST_CONNECTION uses; the Unix socket can answer
    # while the image's temporary server is still creating the database. All shards are checked
    # in each round, so one dead shard does not delay the wait for the others.
    declare -a database_ready=()
    for index in $(seq 1 "$shards"); do
        database_ready[$index]=0
    done
    for attempt in $(seq 1 60); do
        pending=0
        for index in $(seq 1 "$shards"); do
            if [ "${database_ready[$index]}" = 1 ]; then
                continue
            fi
            database="$SUITE_DB-$index"
            if docker exec "$database" pg_isready -h 127.0.0.1 -U rmauser -d rmadev >/dev/null 2>&1; then
                database_ready[$index]=1
            else
                pending=1
            fi
        done
        if [ "$pending" = 0 ]; then
            break
        fi
        sleep 1
    done
    for index in $(seq 1 "$shards"); do
        [ "${database_ready[$index]}" = 1 ] || fail "suite" "$SUITE_DB-$index did not become ready for connections"
    done

    # A copy of the working tree, uncommitted changes included: this is the checkout being checked,
    # not the last commit. bin/ and obj/ are left out so a Windows build artefact cannot shadow the
    # container's build, and data/ is the pg volume on this machine, not source.
    SUITE_DIR=$(mktemp -d)
    tar -cf - --exclude=./.git --exclude=./data --exclude='*/bin' --exclude='*/obj' . \
        | tar -xf - -C "$SUITE_DIR"

    local mount
    mount=$(hostpath "$SUITE_DIR")

    MSYS_NO_PATHCONV=1 docker run --rm --network "$SUITE_NETWORK" \
        -v rma-verify-all-nuget:/root/.nuget/packages \
        -v rma-verify-all-playwright:/root/.cache/ms-playwright \
        -v "$mount:/build" -w /build \
        -e RMA_TEST_CONNECTION="Host=$SUITE_DB-1;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword" \
        -e RMA_GATE_SHARDS="$shards" \
        -e RMA_SUITE_DB="$SUITE_DB" \
        "$SDK_IMAGE" bash -lc '
            set -euo pipefail
            dotnet restore AIEnabledRma.slnx --locked-mode
            dotnet build AIEnabledRma.slnx --no-restore -warnaserror

            # A migration left uncommitted, or a model changed without one, builds and passes every
            # test in this repository and then fails at `rma db migrate` in a deployment.
            dotnet tool restore
            dotnet ef migrations has-pending-model-changes \
                --project src/AIEnabledRma.Data \
                --no-build \
                --configuration Debug

            # The browser test is a test of every change, so this gate names a browser the same way
            # ci.yml does. A container has none, the test then skips, and the check below fails the
            # run for a reason that has nothing to do with the database it names. The download and
            # the browser it unpacks live in the volume above, so only a machine that has not run
            # this gate with a browser pays for it.
            browser_version=$(sed -n "s/.*Include=\"Microsoft.Playwright\" Version=\"\([^\"]*\)\".*/\1/p" Directory.Packages.props)
            [ -n "$browser_version" ] || { echo "Directory.Packages.props does not pin Microsoft.Playwright." >&2; exit 1; }
            browser_package=/root/.nuget/packages/microsoft.playwright/$browser_version/.playwright
            [ -d "$browser_package" ] || { echo "Microsoft.Playwright $browser_version is not in the restored packages." >&2; exit 1; }
            "$browser_package/node/linux-x64/node" "$browser_package/package/cli.js" install --with-deps chromium
            export RMA_BROWSER_PATH=$(ls -d /root/.cache/ms-playwright/chromium-*/chrome-linux*/chrome | tail -1)

            # The scale rehearsal is excluded: it builds 1,200 synthetic articles and 240
            # questions, which is a measurement rather than a gate, and it is the slowest thing in
            # the suite by an order of magnitude. Run it by name, on the commit that changes the
            # retriever: dotnet test tests/AIEnabledRma.Tests --filter "FullyQualifiedName~HybridScaleTests"
            if [ "${RMA_GATE_SHARDS:-1}" -gt 1 ]; then
                dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build --list-tests > list-tests.log
                shard_pids=()
                for shard in $(seq 1 "$RMA_GATE_SHARDS"); do
                    filter=$(bash ./scripts/test-shard.sh "$shard" "$RMA_GATE_SHARDS" list-tests.log scripts/test-shard-weights.tsv)
                    if [ -z "$filter" ]; then
                        echo "scripts/test-shard.sh produced no filter for shard $shard" >&2
                        exit 1
                    fi
                    classes=0
                    for c in ${filter//|/ }; do classes=$((classes + 1)); done
                    echo "shard $shard of $RMA_GATE_SHARDS: $classes test class(es)"
                    RMA_TEST_CONNECTION="Host=$RMA_SUITE_DB-$shard;Port=5432;Database=rmadev;Username=rmauser;Password=rmapassword" \
                        dotnet test AIEnabledRma.slnx --no-build --filter "($filter)&FullyQualifiedName!~HybridScaleTests" --logger "console;verbosity=normal" > "test-shard-$shard.log" 2>&1 &
                    shard_pids+=($!)
                done
                shard_failed=0
                for pid in "${shard_pids[@]}"; do
                    wait "$pid" || shard_failed=1
                done
                cat test-shard-*.log > test.log
                # Print the combined log the way the serial branch does: the copy is deleted on
                # exit, so a failed shard with no output above leaves nothing to diagnose.
                cat test.log
                if [ "$shard_failed" -ne 0 ]; then
                    echo "a test shard failed; its output is in the combined log above" >&2
                    exit 1
                fi
            else
                dotnet test AIEnabledRma.slnx --no-build --filter "FullyQualifiedName!~HybridScaleTests" --logger "console;verbosity=normal" | tee test.log
            fi

            if grep -Eq "Skipped:[[:space:]]+[1-9]" test.log; then
                echo "tests were skipped: the live suites must run against the service database" >&2
                exit 1
            fi

            if ! grep -Eq "Total tests:[[:space:]]+[1-9]" test.log; then
                echo "no tests ran" >&2
                exit 1
            fi

            # The same audit CI runs, last: a restore against the locked file still resolves
            # transitive packages, and one of them can acquire a published advisory the day after a
            # green run. This needs the live advisory feed, so an offline machine fails here rather
            # than reporting a pass CI would not give.
            dotnet list AIEnabledRma.slnx package --vulnerable --include-transitive | tee vulnerable.log
            if grep -q "has the following vulnerable packages" vulnerable.log; then
                echo "a dependency has a known vulnerability" >&2
                exit 1
            fi
        '
}

auth() {
    step "auth: realm import, both flows and the tokens the transport must refuse"
    ./scripts/verify-auth.sh
}

images() {
    step "images: build all three, boot both corpus hosts, start the production web service"
    ./scripts/verify-images.sh

    # The runtime-images job's other step. A pack that resolves and cannot serve is a deployment
    # finding this out, so the local gate checks the same two things the job does.
    step "pack: resolve docker-compose.prod.yml and check every wait it declares can finish"
    ./scripts/verify-compose.sh

    # The alert rules are the only reader of the counters. A rule that never fires reads exactly
    # like a deployment with nothing to report, so the unit test is part of the gate.
    step "alerts: the scrape configuration resolves and every rule fires on the series it names"
    ./scripts/verify-alerts.sh

    # The committed Caddyfile is what a deployment serves through. The proxy check drives it with
    # Caddy's internal CA and two stub upstreams, so both HTTPS routes are proved without a public
    # hostname or an ACME account.
    step "proxy: the committed Caddyfile serves both front doors over HTTPS"
    ./scripts/verify-proxy.sh
}

image_scan() {
    step "image-scan: build the four images, scan them for fixed HIGH/CRITICAL CVEs, write SBOMs"
    ./scripts/verify-image-scan.sh
}

restore() {
    step "restore: back up a database off the host, restore the newest copy into a scratch one, migrate and query it"
    ./scripts/restore-drill.sh
}

# The same history scan the `history` check runs on every pull request: the same pinned scanner
# image and config, over every commit and ref in the checkout. The full history matters because a
# credential removed by a later commit is still in the object store; a key that later reaches an
# allowlist is why the scan prints the allowlist decision in its own output.
secrets() {
    step "secrets: gitleaks over every commit and ref with the pinned image"
    command -v docker >/dev/null 2>&1 || fail "secrets" "docker is required"

    MSYS2_ARG_CONV_EXCL='*' docker run --rm \
        -e GIT_CONFIG_COUNT=1 \
        -e GIT_CONFIG_KEY_0=safe.directory \
        -e GIT_CONFIG_VALUE_0=/repo \
        -v "$(hostpath "$REPO_ROOT"):/repo" \
        "$GITLEAKS_IMAGE" \
        detect --source /repo --log-opts=--all \
          --config /repo/.gitleaks.toml --redact --exit-code 1 \
        || fail "secrets" "gitleaks found a credential or could not scan; see the output above"
}

# The release rehearsal is a required check too: two deploys of one commit, a rollback and a second
# rollback in its own compose project. It is the one path where a bad deploy can still be undone.
release() {
    step "release: deploy twice, roll back twice, and check what the rollback promised"
    ./scripts/release-rehearsal.sh
}

if [ "$#" -eq 0 ]; then
    set -- suite auth images image-scan restore secrets release
fi

for requested in "$@"; do
    case $requested in
        suite) suite ;;
        auth) auth ;;
        images) images ;;
        image-scan) image_scan ;;
        restore) restore ;;
        secrets) secrets ;;
        release) release ;;
        *) fail "unknown step" "$requested (expected one of suite, auth, images, image-scan, restore, secrets, release)" ;;
    esac
done

printf '\nall requested gates passed\n'
