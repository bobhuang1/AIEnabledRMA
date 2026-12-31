#!/usr/bin/env bash
#
# Runs a command with `age` and `age-keygen` on PATH, downloading the official release archive first
# if the host has neither. Nothing is installed, and the download is deleted when the command ends.
#
# The restore drill is the gate that needs them: `scripts/backup.sh` encrypts the dump with age, so
# `scripts/restore-drill.sh` stops at its first check without the two binaries. Every machine this
# repository was worked on lacked them, and the download-and-PATH sequence was copied into the docs
# twice before it drifted. It lives here once, and the docs point at it.
#
# Usage:
#   scripts/with-age.sh scripts/verify-all.sh restore
#   scripts/with-age.sh scripts/restore-drill.sh
#
# The archive is verified against the SHA-256 of the official v1.4.0 release asset for the host's
# platform and architecture before it is extracted. A mismatch stops the script with the expected
# and actual digest, and an AGE_VERSION without a pinned digest is refused before the download.
# The three pinned digests were re-checked on 2026-12-25 against the `digest` field of the v1.4.0
# assets in the GitHub releases API (https://api.github.com/repos/FiloSottile/age/releases/tags/v1.4.0),
# and all three matched.
# The release also publishes a Sigsum `.proof` file beside each archive: a log-inclusion proof that
# the age project released those bytes, checked with the two public keys in its SIGSUM.md. On
# 2026-12-25 the three matching proof files were downloaded and their SHA-256 recorded here:
# windows-amd64.zip.proof b126e9c46afc129590843203abe6774d81a4e973fc4d46bc835a1b00f6a68737
# (1921 bytes), linux-amd64.tar.gz.proof ceca6514c1e74e3e17de97e17736b0b1cfc59deab9a11bb9ac12ef4b2477f865
# (1996 bytes), linux-arm64.tar.gz.proof a44288eeefa0fa2a03dcd2bab72ad44224964c9511aabbe02c56f64fce43df2e
# (1921 bytes). The proofs are checked by `scripts/verify-age-proof.sh` (the restore-drill-scheduled
# workflow runs it); the archive digests above are the check this script enforces on every run.
#
# Environment:
#   AGE_VERSION  release to download (default 1.4.0, the version the 2026-12-09 gate passed with);
#                when set, that pinned release is downloaded and verified even if age is installed;
#                only versions with a pinned digest below are accepted
#   TMPDIR       where the download goes (default /tmp)
#
# A host that already has both binaries and did not set AGE_VERSION runs the command with no download,
# so this is the same line on a machine where age is installed and one where it is not.
#
# Requirements: curl (or wget), unzip on Windows or tar on Linux, sha256sum, shasum or openssl to
# verify the archive, and network access to github.com/FiloSottile/age/releases. Install age from a
# package where one exists — on Debian and Ubuntu, `sudo apt install age` — and this script becomes
# a passthrough.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

if [ "$#" -eq 0 ]; then
    echo "usage: scripts/with-age.sh <command> [args...]" >&2
    exit 2
fi

if [ -z "${AGE_VERSION:-}" ] && command -v age >/dev/null 2>&1 && command -v age-keygen >/dev/null 2>&1; then
    exec "$@"
fi

AGE_VERSION=${AGE_VERSION:-1.4.0}

case "$(uname -s)" in
    MINGW* | MSYS* | CYGWIN*) platform=windows ;;
    Linux) platform=linux ;;
    *)
        echo "with-age: no age release is downloaded for $(uname -s); install age from a package" >&2
        exit 1
        ;;
esac

case "$(uname -m)" in
    x86_64 | amd64) architecture=amd64 ;;
    aarch64 | arm64) architecture=arm64 ;;
    *)
        echo "with-age: no age release is downloaded for $(uname -m); install age from a package" >&2
        exit 1
        ;;
esac

case "$platform" in
    windows)
        extension=zip
        downloader=curl
        ;;
    linux)
        extension=tar.gz
        downloader=curl
        ;;
esac

# SHA-256 of the official v1.4.0 release assets, from
# https://github.com/FiloSottile/age/releases/download/v1.4.0/.
pinned_age_sha256() {
    case "$AGE_VERSION:$platform:$architecture" in
        1.4.0:windows:amd64) printf '%s\n' '127128b0b996b289f83515cf623665c720260cbfbb3546fbf5954e5f50b7b45f' ;;
        1.4.0:linux:amd64) printf '%s\n' '63d2f666efd5456eff86c956449ecb322f2b6eb6c5a5af4714ebb318650867cd' ;;
        1.4.0:linux:arm64) printf '%s\n' '2d6f8a8c3eb30f365103993601a71fce71e57eeccf6a4c43c42192f899eab436' ;;
        *) return 1 ;;
    esac
}

pinned=$(pinned_age_sha256) || {
    echo "with-age: no pinned SHA-256 for age v$AGE_VERSION ($platform-$architecture); add its digest to scripts/with-age.sh or install age from a package" >&2
    exit 1
}

if ! command -v curl >/dev/null 2>&1; then
    if command -v wget >/dev/null 2>&1; then
        downloader=wget
    else
        echo "with-age: curl or wget is required to download age $AGE_VERSION" >&2
        exit 1
    fi
fi

download=$(mktemp -d "${TMPDIR:-/tmp}/age-$AGE_VERSION-XXXXXX")
cleanup() { rm -rf "$download"; }
trap cleanup EXIT

archive="$download/age.$extension"
url="https://github.com/FiloSottile/age/releases/download/v$AGE_VERSION/age-v$AGE_VERSION-$platform-$architecture.$extension"

printf 'with-age: %s is not on PATH; downloading age v%s (%s-%s)\n' age "$AGE_VERSION" "$platform" "$architecture" >&2

if [ "$downloader" = curl ]; then
    curl -fsSL -o "$archive" "$url"
else
    wget -q -O "$archive" "$url"
fi

if command -v sha256sum >/dev/null 2>&1; then
    actual=$(sha256sum "$archive" | awk '{print $1}' | tr 'A-F' 'a-f')
elif command -v shasum >/dev/null 2>&1; then
    actual=$(shasum -a 256 "$archive" | awk '{print $1}' | tr 'A-F' 'a-f')
elif command -v openssl >/dev/null 2>&1; then
    actual=$(openssl dgst -sha256 "$archive" | awk '{print $NF}' | tr 'A-F' 'a-f')
else
    echo "with-age: sha256sum, shasum or openssl is required to verify age v$AGE_VERSION" >&2
    exit 1
fi

if [ "$actual" != "$pinned" ]; then
    echo "with-age: SHA-256 mismatch for age v$AGE_VERSION ($platform-$architecture)" >&2
    echo "with-age: expected $pinned" >&2
    echo "with-age: actual   $actual" >&2
    exit 1
fi

printf 'with-age: SHA-256 verified for age v%s (%s-%s)\n' "$AGE_VERSION" "$platform" "$architecture" >&2

case "$extension" in
    zip) unzip -qo "$archive" -d "$download" ;;
    tar.gz) tar -xzf "$archive" -C "$download" ;;
esac

# The release unpacks an `age/` directory that holds age and age-keygen beside the plugin binaries.
if [ ! -x "$download/age/age" ] && [ ! -x "$download/age/age.exe" ]; then
    echo "with-age: the $extension did not contain age/" >&2
    exit 1
fi

# Not `exec`: the trap has to run, so the download does not stay behind.
status=0
PATH="$download/age:$PATH" "$@" || status=$?

exit "$status"
