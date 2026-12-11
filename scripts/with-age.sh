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
# Environment:
#   AGE_VERSION  release to download (default 1.4.0, the version the 2026-12-09 gate passed with)
#   TMPDIR       where the download goes (default /tmp)
#
# A host that already has both binaries runs the command with no download, so this is the same line
# on a machine where age is installed and one where it is not.
#
# Requirements: curl (or wget), unzip on Windows or tar on Linux, and network access to
# github.com/FiloSottile/age/releases. Install age from a package where one exists — on Debian and
# Ubuntu, `sudo apt install age` — and this script becomes a passthrough.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

if [ "$#" -eq 0 ]; then
    echo "usage: scripts/with-age.sh <command> [args...]" >&2
    exit 2
fi

if command -v age >/dev/null 2>&1 && command -v age-keygen >/dev/null 2>&1; then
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
