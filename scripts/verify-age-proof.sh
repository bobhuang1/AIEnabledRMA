#!/usr/bin/env bash
#
# Verifies the three age v1.4.0 release archives we pin against their published Sigsum proofs.
#
# `scripts/with-age.sh` checks the archive it downloads against a pinned SHA-256. That proves the
# bytes match the value written here; the Sigsum proof is the age project's own record, in a public
# append-only log, that the archive is one it released. The age project's SIGSUM.md
# (https://github.com/FiloSottile/age/blob/v1.4.0/SIGSUM.md) names the two public keys and the
# policy `sigsum-generic-2025-1`, both copied below.
#
# Usage:
#   scripts/verify-age-proof.sh
#
# Environment:
#   AGE_VERSION    release to check (default 1.4.0; only 1.4.0 has pinned keys in this script)
#   SIGSUM_VERIFY  path to sigsum-verify (default: sigsum-verify on PATH)
#   TMPDIR         where the downloads go (default /tmp)
#
# Requirements: curl or wget, sigsum-verify v0.13.1
# (`go install sigsum.org/sigsum-go/cmd/sigsum-verify@v0.13.1`), and network access to the age
# release downloads on github.com.
#
# Exit: 0 when every proof verifies; 1 when a proof or a download fails; 2 when a tool or the
# release version is missing.

set -euo pipefail

AGE_VERSION=${AGE_VERSION:-1.4.0}
if [ "$AGE_VERSION" != "1.4.0" ]; then
    echo "verify-age-proof: only age v1.4.0 has pinned Sigsum keys in this script; got $AGE_VERSION" >&2
    exit 2
fi

if [ -n "${SIGSUM_VERIFY:-}" ]; then
    verify=$SIGSUM_VERIFY
else
    verify=$(command -v sigsum-verify || true)
fi
if [ -z "$verify" ] || [ ! -x "$verify" ]; then
    echo "verify-age-proof: sigsum-verify is required; install it with: go install sigsum.org/sigsum-go/cmd/sigsum-verify@v0.13.1" >&2
    exit 2
fi

downloader=""
if command -v curl >/dev/null 2>&1; then
    downloader=curl
elif command -v wget >/dev/null 2>&1; then
    downloader=wget
else
    echo "verify-age-proof: curl or wget is required to download age $AGE_VERSION" >&2
    exit 2
fi

work=$(mktemp -d "${TMPDIR:-/tmp}/age-proof-$AGE_VERSION-XXXXXX")
cleanup() { rm -rf "$work"; }
trap cleanup EXIT

# The two Sigsum public keys from SIGSUM.md at v1.4.0.
cat >"$work/age-sigsum-key.pub" <<'EOF'
ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIM1WpnEswJLPzvXJDiswowy48U+G+G1kmgwUE2eaRHZG
ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAz2WM5CyPLqiNjk7CLl4roDXwKhQ0QExXLebukZEZFS
EOF

failed=0

for asset in linux-amd64.tar.gz linux-arm64.tar.gz windows-amd64.zip; do
    url="https://github.com/FiloSottile/age/releases/download/v$AGE_VERSION/age-v$AGE_VERSION-$asset"
    archive="$work/age-v$AGE_VERSION-$asset"
    proof="$archive.proof"

    if [ "$downloader" = curl ]; then
        if ! curl -fsSL -o "$archive" "$url" || ! curl -fsSL -o "$proof" "$url.proof"; then
            echo "verify-age-proof: could not download $asset or its proof" >&2
            failed=1
            continue
        fi
    else
        if ! wget -q -O "$archive" "$url" || ! wget -q -O "$proof" "$url.proof"; then
            echo "verify-age-proof: could not download $asset or its proof" >&2
            failed=1
            continue
        fi
    fi

    if "$verify" -k "$work/age-sigsum-key.pub" -P sigsum-generic-2025-1 "$proof" <"$archive"; then
        printf 'ok    %s matches its Sigsum proof\n' "$asset"
    else
        printf 'FAIL  %s does not match its Sigsum proof\n' "$asset" >&2
        failed=1
    fi

    # Fail-closed check: a changed copy of the same archive must be refused. A verifier that
    # accepts anything would pass the line above too, and this check proves it does not.
    tampered="$work/tampered-$asset"
    cp "$archive" "$tampered"
    printf 'x' >>"$tampered"
    if "$verify" -k "$work/age-sigsum-key.pub" -P sigsum-generic-2025-1 "$proof" <"$tampered" >/dev/null 2>&1; then
        printf 'FAIL  tampered %s was accepted; the check does not fail closed\n' "$asset" >&2
        failed=1
    else
        printf 'ok    %s: tampered copy is refused\n' "$asset"
    fi
done

if [ "$failed" -ne 0 ]; then
    echo "verify-age-proof: at least one age release archive failed proof verification" >&2
    exit 1
fi

printf '\nage: all three v%s release archives match their Sigsum proofs\n' "$AGE_VERSION"
