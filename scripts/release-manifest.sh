#!/usr/bin/env bash
#
# Write the release evidence manifest: the release tag, the commit, and for each of the four
# images its local image ID, revision label and the SHA-256 of its CycloneDX SBOM.
#
# `scripts/verify-image-scan.sh` builds the four images as rma-scan-<name>:local and writes
# artifacts/sbom/<name>.cdx.json. With KEEP_IMAGES=1 the images stay behind for this script. CI
# uploads the SBOMs as run artifacts, which GitHub deletes after a while; the release-evidence
# workflow attaches this manifest and the SBOMs to the GitHub Release for the tag so the evidence
# outlives the run.
#
# Usage:
#   scripts/release-manifest.sh <tag>
#   KEEP_IMAGES=1 scripts/verify-image-scan.sh && scripts/release-manifest.sh v1.2.3
#
# Environment:
#   DOCKER          docker binary (default docker)
#   SBOM_DIR        directory holding <name>.cdx.json (default artifacts/sbom)
#   MANIFEST_PATH   output file (default artifacts/release-manifest.json)
#   GIT_REVISION    commit recorded in the manifest (default the checkout's HEAD commit)
#
# Requirements: bash, docker for image metadata, perl with JSON::PP for the JSON, and sha256sum,
# shasum or openssl for the SBOM hashes.
#
# Exit: 0 the manifest is written and its path is printed; 1 an image or SBOM is missing or
# unreadable; 2 bad usage or a missing tool.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

if [ "$#" -eq 1 ]; then
    case "$1" in
        -h|--help) usage 0 ;;
    esac
elif [ "$#" -ne 1 ]; then
    usage 2
fi

tag=$1
if ! [[ "$tag" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]]; then
    echo "release-manifest: tag '$tag' is not a safe release tag." >&2
    exit 2
fi

DOCKER=${DOCKER:-docker}
SBOM_DIR=${SBOM_DIR:-artifacts/sbom}
MANIFEST_PATH=${MANIFEST_PATH:-artifacts/release-manifest.json}

command -v perl >/dev/null 2>&1 || { echo "release-manifest: perl is required for the JSON output." >&2; exit 2; }
perl -MJSON::PP -e 1 >/dev/null 2>&1 || { echo "release-manifest: perl JSON::PP is required for the JSON output." >&2; exit 2; }
if ! command -v "$DOCKER" >/dev/null 2>&1; then
    echo "release-manifest: $DOCKER is required to read the image metadata." >&2
    exit 2
fi

sha256_file() {
    local file=$1
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$file" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$file" | awk '{print $1}'
    elif command -v openssl >/dev/null 2>&1; then
        openssl dgst -sha256 "$file" | awk '{print $NF}'
    else
        echo "release-manifest: sha256sum, shasum or openssl is required for the SBOM hashes." >&2
        exit 2
    fi
}

if ! command -v sha256sum >/dev/null 2>&1 \
    && ! command -v shasum >/dev/null 2>&1 \
    && ! command -v openssl >/dev/null 2>&1; then
    echo "release-manifest: sha256sum, shasum or openssl is required for the SBOM hashes." >&2
    exit 2
fi

revision=${GIT_REVISION:-}
if [ -z "$revision" ]; then
    revision=$(git rev-parse --verify HEAD 2>/dev/null) \
        || { echo "release-manifest: git cannot name this checkout's commit; set GIT_REVISION=<sha>." >&2; exit 2; }
fi
if ! [[ "$revision" =~ ^[0-9a-f]{7,40}$ ]]; then
    echo "release-manifest: GIT_REVISION must be a commit sha." >&2
    exit 2
fi

rows=$(mktemp)
trap 'rm -f "$rows"' EXIT

for name in web mcp rag dbadmin; do
    image="rma-scan-$name:local"
    sbom="$SBOM_DIR/$name.cdx.json"

    if [ ! -f "$sbom" ]; then
        echo "release-manifest: missing SBOM $sbom; run scripts/verify-image-scan.sh first." >&2
        exit 1
    fi

    if ! id=$("$DOCKER" image inspect --format '{{.Id}}' "$image" 2>/dev/null) || [ -z "$id" ]; then
        echo "release-manifest: image $image is not present; run KEEP_IMAGES=1 scripts/verify-image-scan.sh first." >&2
        exit 1
    fi

    label=$("$DOCKER" image inspect \
        --format '{{with .Config.Labels}}{{index . "org.opencontainers.image.revision"}}{{end}}' \
        "$image" 2>/dev/null) || label=""
    if [ "$label" != "$revision" ]; then
        echo "release-manifest: image $image revision label '${label:-<missing>}' does not match '$revision'; build it with scripts/verify-image-scan.sh at that commit." >&2
        exit 1
    fi

    hash=$(sha256_file "$sbom")
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' \
        "$name" "$image" "$id" "$label" "$(basename "$sbom")" "$hash" >> "$rows"
done

mkdir -p "$(dirname "$MANIFEST_PATH")"
generated=$(date -u +%Y-%m-%dT%H:%M:%SZ)

TAG="$tag" COMMIT="$revision" GENERATED="$generated" perl -MJSON::PP -e '
    my %doc = (
        tag => $ENV{TAG},
        commit => $ENV{COMMIT},
        generated_at => $ENV{GENERATED},
        images => [],
    );
    while (<STDIN>) {
        chomp;
        my ($name, $image, $id, $revision, $sbom, $sha) = split /\t/, $_, 6;
        push @{$doc{images}}, {
            name => $name,
            image => $image,
            id => $id,
            revision => $revision,
            sbom => $sbom,
            sbom_sha256 => $sha,
        };
    }
    print JSON::PP->new->utf8->canonical->pretty->encode(\%doc);
' < "$rows" > "$MANIFEST_PATH"

printf 'release manifest: %s\n' "$MANIFEST_PATH"
