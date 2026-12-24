#!/usr/bin/env bash
#
# Builds the four images this repository ships and checks each for known vulnerabilities, then
# writes a CycloneDX SBOM for each.
#
# The NuGet audit in ci.yml reads the dependency graph the lock files describe. It cannot see the
# base image's operating-system packages, the runtime the framework sits on, or anything a Dockerfile
# adds, and those are exactly what a deployment runs. Trivy reads the image itself, so this is the
# other half of the same question: "does what we ship contain a known vulnerability".
#
# The images are exported with `docker save` and scanned from the tar rather than through the
# daemon's socket. A socket mount is the faster path and it is also the one that is spelled
# differently on Windows (`//./pipe/docker_engine`) and on Linux, which would make the gate two
# commands wearing one name. The tar is the same bytes on both.
#
# A finding fails the run only when a fix exists (`--ignore-unfixed`). An unfixed CVE in a base image
# cannot be closed by anything this repository does, and a gate that stays red until upstream
# publishes is a gate that gets muted; it is still listed in the SBOM, which is where it should be
# read. Severity is HIGH and CRITICAL: the audit in ci.yml already fails on a vulnerable NuGet
# package, so the bar here matches the one that exists.
#
# Usage:
#   scripts/verify-image-scan.sh
#   KEEP_IMAGES=1 scripts/verify-image-scan.sh     # leave the four images behind
#
# Environment:
#   SBOM_DIR            where the CycloneDX documents go (default artifacts/sbom, ignored by git)
#   TRIVY_IMAGE         the scanner, pinned by digest (see the default below)
#   SCAN_SEVERITY       severities that fail the run (default HIGH,CRITICAL)
#   TRIVY_CACHE_VOLUME  docker volume that keeps the vulnerability database between runs
#   TRIVY_CACHE_DIR     host directory bind-mounted as the scanner cache instead of the volume.
#                       CI points this at an actions/cache directory so the vulnerability database
#                       survives between runs; Trivy still checks freshness on every scan.
#   RMA_IMAGE_CACHE=1   push and pull the image layer cache through the GitHub Actions cache, using
#                       the same scopes as scripts/verify-images.sh so the two jobs reuse layers
#   RMA_IMAGE_REVISION  label value written into the images (default: git HEAD, else "unknown")
#   KEEP_IMAGES=1       leave the built images behind after a passing run
#
# Exit: 0 every image is clean, 1 a finding, 2 a requirement is missing or an image did not build.
#
# Requirements: docker. It starts no service and publishes no port.

set -euo pipefail

SBOM_DIR=${SBOM_DIR:-artifacts/sbom}
TRIVY_IMAGE=${TRIVY_IMAGE:-aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36}
SCAN_SEVERITY=${SCAN_SEVERITY:-HIGH,CRITICAL}
TRIVY_CACHE_VOLUME=${TRIVY_CACHE_VOLUME:-rma-trivy-cache}
REVISION=${RMA_IMAGE_REVISION:-$(git rev-parse HEAD 2>/dev/null || echo unknown)}

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

# A host directory, when named, is created and made absolute before any container mounts it. The
# default stays a named volume, which is what a workstation with no CI cache should use.
if [ -n "${TRIVY_CACHE_DIR:-}" ]; then
    mkdir -p "$TRIVY_CACHE_DIR"
    TRIVY_CACHE_DIR=$(cd "$TRIVY_CACHE_DIR" && pwd)
fi

command -v docker >/dev/null 2>&1 || { echo "verify-image-scan: docker is required" >&2; exit 2; }

# docker.exe reads host paths rather than the shell's /c/... form, and the tar directory and the
# SBOM directory are both mounted into the scanner.
hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

failures=0
pass() { printf 'ok    %s\n' "$1"; }
fail() {
    printf 'FAIL  %s\n        %s\n' "$1" "${2:-}" >&2
    failures=$((failures + 1))
}

WORK=$(mktemp -d)
mkdir -p "$SBOM_DIR"

# Absolute, because docker reads a relative host path as a volume name and refuses it. The
# directory is mounted, so it has to exist on this side first.
SBOM_DIR=$(cd "$SBOM_DIR" && pwd)

cleanup() {
    rm -rf "$WORK"

    if [ "${KEEP_IMAGES:-0}" != 1 ]; then
        for name in web mcp rag dbadmin; do
            docker image rm "rma-scan-$name:local" >/dev/null 2>&1 || true
        done
    fi
}

trap cleanup EXIT

# Every container path is absolute and the argument conversion is disabled for this call so the
# scanner sees them as written; on Linux the variable is inert.
trivy() {
    local cache
    if [ -n "${TRIVY_CACHE_DIR:-}" ]; then
        cache="$(hostpath "$TRIVY_CACHE_DIR"):/root/.cache"
    else
        cache="$TRIVY_CACHE_VOLUME:/root/.cache"
    fi

    MSYS2_ARG_CONV_EXCL='*' docker run --rm \
        -v "$(hostpath "$WORK"):/scan" \
        -v "$(hostpath "$SBOM_DIR"):/sbom" \
        -v "$cache" \
        "$TRIVY_IMAGE" image "$@"
}

scan_image() {
    name=$1
    dockerfile=$2
    scope=$3
    image="rma-scan-$name:local"
    local build_args

    build_args=(buildx build --load -f "$dockerfile" -t "$image" --build-arg "GIT_REVISION=$REVISION")

    if [ "${RMA_IMAGE_CACHE:-0}" = 1 ]; then
        # The same scopes scripts/verify-images.sh uses, so the runtime-images job and this job
        # reuse each other's compiled layers instead of building them on separate machines.
        build_args+=(--cache-from "type=gha,scope=$scope" --cache-to "type=gha,mode=max,scope=$scope")
    fi

    if ! docker "${build_args[@]}" . > "$WORK/$name.build.log" 2>&1; then
        fail "$name image builds" "$(tail -n 5 "$WORK/$name.build.log")"
        return 1
    fi

    pass "$name image builds"

    if ! docker save -o "$WORK/$name.tar" "$image" >/dev/null 2>&1; then
        fail "$name image is exported for scanning" "docker save wrote nothing"
        return 1
    fi

    # The scan first, the SBOM after it and regardless of the result: a run that fails has to leave
    # the components behind, because the image is the thing that has to be understood.
    #
    # Exit 1 is a finding and anything else is the scanner not running - a missing image, a volume
    # that docker refused, a database that could not be fetched. Reading every non-zero as "a
    # vulnerability" would report a broken gate as a vulnerable image.
    scan_status=0
    trivy --input "/scan/$name.tar" --scanners vuln \
        --severity "$SCAN_SEVERITY" --ignore-unfixed --exit-code 1 --format table || scan_status=$?

    case $scan_status in
        0) pass "$name has no $SCAN_SEVERITY vulnerability with a published fix" ;;
        1) fail "$name has no $SCAN_SEVERITY vulnerability with a published fix" \
               "the table above names each finding; the SBOM still records the image" ;;
        *) fail "$name was scanned" "the scanner could not run (exit $scan_status)" ;;
    esac

    # Every package is in the document by default for this format; `--list-all-pkgs` is a JSON-format
    # flag and warns on every image if it is passed here.
    if trivy --input "/scan/$name.tar" --scanners vuln \
        --format cyclonedx --output "/sbom/$name.cdx.json"; then
        pass "$name SBOM written to $SBOM_DIR/$name.cdx.json"
    else
        fail "$name SBOM written to $SBOM_DIR/$name.cdx.json"
    fi
}

scan_image web src/AIEnabledRma.Web/Dockerfile Web
scan_image mcp src/AIEnabledRma.Mcp/Dockerfile MCP
scan_image rag src/AIEnabledRma.Rag/Dockerfile RAG
scan_image dbadmin tools/DbAdmin/Dockerfile Ops

if [ "$failures" -gt 0 ]; then
    printf '\n%d problem(s). The SBOMs are in %s.\n' "$failures" "$SBOM_DIR" >&2
    exit 1
fi

printf '\nThe four images carry no %s vulnerability with a published fix, and their SBOMs are in %s.\n' \
    "$SCAN_SEVERITY" "$SBOM_DIR"
