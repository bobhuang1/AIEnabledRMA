#!/usr/bin/env bash
#
# Does this change touch anything but documentation?
#
# Why it exists: the seven check names are required on main, and a run that a path filter skipped
# reports nothing at all - a documentation-only push then reaches main only through an admin bypass.
# So ci.yml and release-rehearsal.yml carry no path filter: every job starts, asks this question, and
# skips the steps that do work when the answer is "documentation". The check reports green in seconds
# and branch protection is satisfied without a bypass.
#
# Documentation is root-level markdown (README.md, plan.md, progress.md, the licence) and anything
# under docs/. knowledge-base/ is deliberately not documentation: its markdown is data the retrieval
# tests read, so a change there can change what the suite sees.
#
# Usage, from a workflow step:
#   run: bash ./scripts/docs-only.sh "${{ github.event_name }}" "${{ github.event.before }}" \
#     "${{ github.event.pull_request.base.sha }}" "${{ github.sha }}"
#
# It writes documentation=true|false to $GITHUB_OUTPUT when that is set, prints the paths it read and
# the decision, and exits 0. A manual dispatch is a person asking for the whole gate, so it answers
# false. Exit 2 means the answer could not be read - no commit to compare with, or git failed - which
# fails the step instead of reporting "documentation" about a diff it never saw.
#
# Test form, with no repository history:
#   printf 'README.md\ndocs/design.md\n' | bash scripts/docs-only.sh --paths

set -euo pipefail

is_documentation() {
  case "$1" in
    docs/*) return 0 ;;
    */*) return 1 ;;
    *.md) return 0 ;;
    *) return 1 ;;
  esac
}

emit() {
  if [ -n "${GITHUB_OUTPUT:-}" ]; then
    printf 'documentation=%s\n' "$1" >> "$GITHUB_OUTPUT"
  fi

  printf 'documentation=%s\n' "$1"
}

# Reads changed paths on stdin, prints each one, and returns 0 when every one of them is documentation.
decide() {
  local documentation=0 path

  while IFS= read -r path; do
    [ -n "$path" ] || continue
    printf '  %s\n' "$path"

    if ! is_documentation "$path"; then
      documentation=1
    fi
  done

  return "$documentation"
}

if [ "${1:-}" = "--paths" ]; then
  if decide; then
    emit true
  else
    emit false
  fi

  exit 0
fi

event=${1:-}
before=${2:-}
pull_request_base=${3:-}
head=${4:-}

case "$event" in
  pull_request) base=$pull_request_base ;;
  push) base=$before ;;
  *)
    echo "A ${event:-manual} run asks for the whole gate; nothing here is documentation."
    emit false
    exit 0
    ;;
esac

if [ -z "$base" ] || [ "$base" = "0000000000000000000000000000000000000000" ]; then
  echo "There is no commit to compare with, so the whole gate runs."
  emit false
  exit 0
fi

if ! changed=$(git diff --name-only "$base...$head"); then
  echo "git diff $base...$head failed, so this run cannot say what the change touches." >&2
  exit 2
fi

if [ -z "$changed" ]; then
  echo "The change is empty, so the whole gate runs."
  emit false
  exit 0
fi

if printf '%s\n' "$changed" | decide; then
  emit true
else
  emit false
fi
