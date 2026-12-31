#!/usr/bin/env bash
#
# Runs the CI checkout and build steps in a fresh Linux checkout inside a container.
#
# GitHub Actions checks out the commit on Linux, where git writes LF files and mode 100755 for a
# command script. A Windows checkout can hide a missing mode or a CRLF file until CI, and the full
# gate in `scripts/verify-all.sh suite` copies the working tree, untracked files included. This
# clones HEAD in the SDK container the suite uses, then runs the same rules and build CI runs on
# the clone: line endings and modes, bash syntax, a command script by its path, locked restore and
# the -warnaserror build. The test suite and the database gates stay with `scripts/verify-all.sh`.
#
# Usage:
#   scripts/verify-linux-checkout.sh
#
# Environment:
#   SDK_IMAGE  container image (default mcr.microsoft.com/dotnet/sdk:10.0, as in verify-all.sh)
#
# Requirements: docker, and a NuGet cache or network for the locked restore.
#
# Exit: 0 when the fresh Linux clone passes every step; 1 when a step fails; 2 when docker is
# missing.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

SDK_IMAGE=${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}

command -v docker >/dev/null 2>&1 || { echo "verify-linux-checkout: docker is required" >&2; exit 2; }

# docker.exe reads host paths rather than the shell's /c/... form.
hostpath() {
    if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

source_mount=$(hostpath "$REPO_ROOT")

if [ -n "$(git status --porcelain 2>/dev/null)" ]; then
    echo "verify-linux-checkout: warning: the working tree has uncommitted changes; this check reads HEAD only." >&2
fi

MSYS_NO_PATHCONV=1 docker run --rm \
    -v "$source_mount:/source:ro" \
    -v rma-verify-linux-nuget:/root/.nuget/packages \
    "$SDK_IMAGE" bash -lc '
        set -euo pipefail
        git config --global --add safe.directory /source
        echo "== clone HEAD with Linux defaults"
        git clone -q /source /tmp/repo
        cd /tmp/repo
        echo "== line endings and script modes"
        ./scripts/check-line-endings.sh
        echo "== shell syntax"
        for script in scripts/*.sh; do bash -n "$script"; done
        echo "ok    scripts parse with bash -n"
        ./scripts/handover-status.sh --closed-only >/dev/null
        echo "ok    command scripts run from the clone"
        echo "== locked restore and build"
        dotnet restore AIEnabledRma.slnx --locked-mode
        dotnet build AIEnabledRma.slnx --no-restore -warnaserror
        echo "linux checkout check passed"
    '
