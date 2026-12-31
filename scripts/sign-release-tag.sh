#!/usr/bin/env bash
#
# Create a signed release tag with the operator's own signing key. The release-evidence workflow
# checks the tag is signed when the repository variable REQUIRE_SIGNED_RELEASE_TAG is true, and
# this is the script that produces a tag that check accepts.
#
# Usage:
#   scripts/sign-release-tag.sh <tag> [<commit>]
#
# <tag> must start with v and hold only letters, digits, dot, underscore or dash. <commit>
# defaults to HEAD. The tag must not exist yet: signing is a statement about one commit, and
# replacing a published tag would make two different artifacts share one name.
#
# The signing key is the operator's own git configuration (`user.signingkey` for GPG, or
# `gpg.format=ssh` with an SSH key), never a repository secret. No key is read or stored here.
#
# Environment:
#   GIT  git binary (default git)
#
# Exit: 0 the signed tag is created; 1 the tag exists or signing failed; 2 bad usage or git cannot
# resolve the commit.

set -euo pipefail

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

if [ "$#" -eq 1 ]; then
    case "$1" in
        -h|--help) usage 0 ;;
    esac
elif [ "$#" -ne 1 ] && [ "$#" -ne 2 ]; then
    usage 2
fi

tag=$1
commit=${2:-HEAD}

if ! [[ "$tag" =~ ^v[A-Za-z0-9][A-Za-z0-9._-]*$ ]]; then
    echo "sign-release-tag: tag '$tag' is not a safe release tag (expected v...)." >&2
    exit 2
fi

GIT=${GIT:-git}
if ! command -v "$GIT" >/dev/null 2>&1; then
    echo "sign-release-tag: $GIT is required." >&2
    exit 2
fi

if ! resolved=$("$GIT" rev-parse --verify --quiet "${commit}^{commit}" 2>/dev/null) || [ -z "$resolved" ]; then
    echo "sign-release-tag: git cannot resolve commit '$commit'." >&2
    exit 2
fi

if "$GIT" rev-parse --verify --quiet "refs/tags/$tag" >/dev/null 2>&1; then
    echo "sign-release-tag: tag '$tag' already exists; delete it first or sign the next version." >&2
    exit 1
fi

if ! "$GIT" tag -s "$tag" "$resolved" -m "Release $tag"; then
    echo "sign-release-tag: git could not sign tag '$tag'. Configure a signing key (user.signingkey for GPG, or gpg.format=ssh with a key)." >&2
    exit 1
fi

printf 'signed release tag %s at %s\n' "$tag" "$resolved"
