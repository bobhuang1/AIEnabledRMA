#!/usr/bin/env bash
#
# Write or verify the release evidence manifest: the release tag, the commit, the workflow
# provenance, and for each of the four images its local image ID, revision label and the SHA-256 of
# its CycloneDX SBOM.
#
# `scripts/verify-image-scan.sh` builds the four images as rma-scan-<name>:local and writes
# artifacts/sbom/<name>.cdx.json. With KEEP_IMAGES=1 the images stay behind for this script. CI
# uploads the SBOMs as run artifacts, which GitHub deletes after a while; the release-evidence
# workflow attaches this manifest and the SBOMs to the GitHub Release for the tag so the evidence
# outlives the run. The provenance block names the workflow run, event, ref and repository that
# produced the evidence, and the workflow attests the manifest and SBOMs as build provenance.
#
# --verify reads an existing manifest instead of writing one: the tag and commit must match, the
# four expected images must each appear once with their rma-scan-<name>:local reference, a sha256:
# image ID and a SHA-256 SBOM hash, each SBOM hash must match the manifest, and the provenance
# block must be complete (builder, repository, event and ref). A GitHub Actions manifest must also
# name the push or workflow_dispatch event, the tag ref, a numeric run id and attempt, the
# repository (when GITHUB_REPOSITORY is set) and a workflow run URL that matches that repository
# and run id. Local images (when Docker and the image are present) must have the recorded ID and
# revision label.
# The release workflow downloads the attached release assets and runs this check, so the check
# proves what was published matches what was built.
#
# Usage:
#   scripts/release-manifest.sh <tag>
#   scripts/release-manifest.sh --verify <tag>
#   KEEP_IMAGES=1 scripts/verify-image-scan.sh && scripts/release-manifest.sh v1.2.3
#
# Environment:
#   DOCKER          docker binary (default docker; required to write, optional to verify)
#   SBOM_DIR        directory holding <name>.cdx.json (default artifacts/sbom)
#   MANIFEST_PATH   output or input file (default artifacts/release-manifest.json)
#   GIT_REVISION    commit recorded in the manifest (default the checkout's HEAD commit)
#   GITHUB_REPOSITORY, GITHUB_SERVER_URL, GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT, GITHUB_EVENT_NAME,
#   GITHUB_REF, GITHUB_ACTIONS  optional provenance values; local defaults are written when unset
#
# Requirements: bash, perl with JSON::PP for the JSON, and sha256sum, shasum or openssl for the
# SBOM hashes; docker for image metadata.
#
# Exit: 0 the manifest is written and its path is printed, or verification passed; 1 an image,
# SBOM or manifest is missing, unreadable or does not match; 2 bad usage or a missing tool.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

mode=write
tag=""
if [ "$#" -eq 1 ]; then
    case "$1" in
        -h|--help) usage 0 ;;
    esac
    tag=$1
elif [ "$#" -eq 2 ] && [ "$1" = "--verify" ]; then
    mode=verify
    tag=$2
else
    usage 2
fi

if ! [[ "$tag" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]]; then
    echo "release-manifest: tag '$tag' is not a safe release tag." >&2
    exit 2
fi

DOCKER=${DOCKER:-docker}
SBOM_DIR=${SBOM_DIR:-artifacts/sbom}
MANIFEST_PATH=${MANIFEST_PATH:-artifacts/release-manifest.json}
IMAGES=(web mcp rag dbadmin)

command -v perl >/dev/null 2>&1 || { echo "release-manifest: perl is required for the JSON output." >&2; exit 2; }
perl -MJSON::PP -e 1 >/dev/null 2>&1 || { echo "release-manifest: perl JSON::PP is required for the JSON output." >&2; exit 2; }
if [ "$mode" = write ] && ! command -v "$DOCKER" >/dev/null 2>&1; then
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

if [ "$mode" = verify ]; then
    if [ ! -f "$MANIFEST_PATH" ]; then
        echo "release-manifest: manifest $MANIFEST_PATH does not exist." >&2
        exit 1
    fi

    rows=$(mktemp)
    trap 'rm -f "$rows"' EXIT

    if ! EXPECTED_TAG="$tag" EXPECTED_COMMIT="$revision" \
        EXPECTED_REPOSITORY="${GITHUB_REPOSITORY:-}" \
        EXPECTED_SERVER="${GITHUB_SERVER_URL:-https://github.com}" \
        EXPECTED_IMAGES="${IMAGES[*]}" \
        perl -MJSON::PP -e '
        local $/;
        my $raw = <STDIN>;
        my $doc = eval { JSON::PP->new->utf8->decode($raw) };
        if (!$doc || ref($doc) ne "HASH") {
            print STDERR "manifest is not a valid JSON object\n";
            exit 1;
        }
        my $manifest_tag = $doc->{tag} // "";
        if ($manifest_tag ne $ENV{EXPECTED_TAG}) {
            print STDERR "manifest tag \x27$manifest_tag\x27 does not match \x27$ENV{EXPECTED_TAG}\x27\n";
            exit 1;
        }
        my $manifest_commit = $doc->{commit} // "";
        if ($manifest_commit ne $ENV{EXPECTED_COMMIT}) {
            print STDERR "manifest commit \x27$manifest_commit\x27 does not match \x27$ENV{EXPECTED_COMMIT}\x27\n";
            exit 1;
        }
        my $images = $doc->{images};
        if (ref($images) ne "ARRAY") {
            print STDERR "manifest has no images array\n";
            exit 1;
        }
        my @expected = split / /, $ENV{EXPECTED_IMAGES};
        my %want = map { $_ => 1 } @expected;
        my %seen;
        for my $image (@$images) {
            if (ref($image) ne "HASH") {
                print STDERR "manifest has a malformed image entry\n";
                exit 1;
            }
            my $name = $image->{name} // "";
            if (!$want{$name}) {
                print STDERR "manifest names an unknown image \x27$name\x27\n";
                exit 1;
            }
            if ($seen{$name}++) {
                print STDERR "manifest lists image \x27$name\x27 more than once\n";
                exit 1;
            }
            my $reference = $image->{image} // "";
            if ($reference ne "rma-scan-$name:local") {
                print STDERR "manifest image \x27$name\x27 names \x27$reference\x27 instead of \x27rma-scan-$name:local\x27\n";
                exit 1;
            }
            if (($image->{id} // "") !~ /^sha256:[0-9a-f]{64}$/) {
                print STDERR "manifest image \x27$name\x27 id is not a sha256 digest\n";
                exit 1;
            }
            if (($image->{revision} // "") ne $ENV{EXPECTED_COMMIT}) {
                print STDERR "manifest image \x27$name\x27 revision does not match commit \x27$ENV{EXPECTED_COMMIT}\x27\n";
                exit 1;
            }
            if (($image->{sbom_sha256} // "") !~ /^[0-9a-f]{64}$/) {
                print STDERR "manifest image \x27$name\x27 sbom_sha256 is not a SHA-256 hex digest\n";
                exit 1;
            }
            my @fields = map { defined $image->{$_} ? $image->{$_} : "" } qw(name image id revision sbom sbom_sha256);
            print join("\t", @fields), "\n";
        }
        for my $name (@expected) {
            if (!$seen{$name}) {
                print STDERR "manifest is missing image \x27$name\x27\n";
                exit 1;
            }
        }
        my $prov = $doc->{provenance};
        if (ref($prov) ne "HASH") {
            print STDERR "manifest has no provenance block\n";
            exit 1;
        }
        for my $field (qw(builder repository workflow_run_id workflow_run_attempt workflow_run_url event ref)) {
            if (!exists $prov->{$field} || !defined $prov->{$field} || ref($prov->{$field})) {
                print STDERR "manifest provenance is missing $field\n";
                exit 1;
            }
        }
        my $builder = $prov->{builder};
        if ($builder ne "github-actions" && $builder ne "local") {
            print STDERR "manifest provenance builder \x27$builder\x27 is not github-actions or local\n";
            exit 1;
        }
        for my $field (qw(repository event ref)) {
            if ($prov->{$field} eq "") {
                print STDERR "manifest provenance is missing $field\n";
                exit 1;
            }
        }
        if ($builder eq "github-actions") {
            for my $field (qw(workflow_run_id workflow_run_attempt workflow_run_url)) {
                if ($prov->{$field} eq "") {
                    print STDERR "manifest provenance is missing $field\n";
                    exit 1;
                }
            }
            if ($prov->{workflow_run_id} !~ /^[0-9]+$/) {
                print STDERR "manifest provenance workflow_run_id \x27$prov->{workflow_run_id}\x27 is not a run id\n";
                exit 1;
            }
            if ($prov->{workflow_run_attempt} !~ /^[0-9]+$/) {
                print STDERR "manifest provenance workflow_run_attempt \x27$prov->{workflow_run_attempt}\x27 is not a run attempt\n";
                exit 1;
            }
            if ($prov->{event} ne "push" && $prov->{event} ne "workflow_dispatch") {
                print STDERR "manifest provenance event \x27$prov->{event}\x27 is not push or workflow_dispatch\n";
                exit 1;
            }
            my $expected_ref = "refs/tags/$ENV{EXPECTED_TAG}";
            if ($prov->{ref} ne $expected_ref) {
                print STDERR "manifest provenance ref \x27$prov->{ref}\x27 does not match \x27$expected_ref\x27\n";
                exit 1;
            }
            my $expected_repo = $ENV{EXPECTED_REPOSITORY} // "";
            if ($expected_repo ne "" && $prov->{repository} ne $expected_repo) {
                print STDERR "manifest provenance repository \x27$prov->{repository}\x27 does not match \x27$expected_repo\x27\n";
                exit 1;
            }
            if ($expected_repo ne "") {
                my $server = $ENV{EXPECTED_SERVER} // "https://github.com";
                $server =~ s{/$}{};
                my $expected_url = "$server/$expected_repo/actions/runs/$prov->{workflow_run_id}";
                if ($prov->{workflow_run_url} ne $expected_url) {
                    print STDERR "manifest provenance workflow_run_url \x27$prov->{workflow_run_url}\x27 does not match \x27$expected_url\x27\n";
                    exit 1;
                }
            }
        }
    ' < "$MANIFEST_PATH" > "$rows"; then
        echo "release-manifest: verification failed for $MANIFEST_PATH." >&2
        exit 1
    fi

    while IFS=$'\t' read -r name image id label sbom sha; do
        [ -n "$name" ] || continue

        expected_sbom="$name.cdx.json"
        if [ "$sbom" != "$expected_sbom" ]; then
            echo "release-manifest: image $name names SBOM '$sbom' instead of '$expected_sbom'." >&2
            exit 1
        fi

        file="$SBOM_DIR/$sbom"
        if [ ! -f "$file" ]; then
            echo "release-manifest: missing SBOM $file; download the release assets or run scripts/verify-image-scan.sh first." >&2
            exit 1
        fi

        actual=$(sha256_file "$file")
        if [ "$actual" != "$sha" ]; then
            echo "release-manifest: SBOM $file SHA-256 '$actual' does not match manifest '$sha'." >&2
            exit 1
        fi

        # The local image is optional here: verification runs where the evidence is checked, and
        # Docker or the built image may not be present. When both are present, they must agree
        # with the manifest, so a rebuilt or replaced image cannot keep old evidence.
        if actual_id=$("$DOCKER" image inspect --format '{{.Id}}' "$image" 2>/dev/null) && [ -n "$actual_id" ]; then
            if [ "$actual_id" != "$id" ]; then
                echo "release-manifest: image $image ID '$actual_id' does not match manifest '$id'." >&2
                exit 1
            fi

            actual_label=$("$DOCKER" image inspect \
                --format '{{with .Config.Labels}}{{index . "org.opencontainers.image.revision"}}{{end}}' \
                "$image" 2>/dev/null) || actual_label=""
            if [ "$actual_label" != "$label" ]; then
                echo "release-manifest: image $image revision label '${actual_label:-<missing>}' does not match manifest '$label'." >&2
                exit 1
            fi
        fi
    done < "$rows"

    printf 'release manifest verified: %s\n' "$MANIFEST_PATH"
    exit 0
fi

rows=$(mktemp)
trap 'rm -f "$rows"' EXIT

for name in "${IMAGES[@]}"; do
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

builder=local
if [ -n "${GITHUB_ACTIONS:-}" ]; then
    builder=github-actions
fi
repository=${GITHUB_REPOSITORY:-local}
run_id=${GITHUB_RUN_ID:-}
run_attempt=${GITHUB_RUN_ATTEMPT:-}
event=${GITHUB_EVENT_NAME:-local}
ref=${GITHUB_REF:-local}
server=${GITHUB_SERVER_URL:-https://github.com}
run_url=""
if [ -n "${GITHUB_REPOSITORY:-}" ] && [ -n "$run_id" ]; then
    run_url="${server%/}/${repository}/actions/runs/${run_id}"
fi

TAG="$tag" COMMIT="$revision" GENERATED="$generated" \
    PROV_BUILDER="$builder" PROV_REPOSITORY="$repository" PROV_RUN_ID="$run_id" \
    PROV_RUN_ATTEMPT="$run_attempt" PROV_RUN_URL="$run_url" PROV_EVENT="$event" PROV_REF="$ref" \
    perl -MJSON::PP -e '
    my %doc = (
        tag => $ENV{TAG},
        commit => $ENV{COMMIT},
        generated_at => $ENV{GENERATED},
        provenance => {
            builder => $ENV{PROV_BUILDER},
            repository => $ENV{PROV_REPOSITORY},
            workflow_run_id => $ENV{PROV_RUN_ID},
            workflow_run_attempt => $ENV{PROV_RUN_ATTEMPT},
            workflow_run_url => $ENV{PROV_RUN_URL},
            event => $ENV{PROV_EVENT},
            ref => $ENV{PROV_REF},
        },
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
