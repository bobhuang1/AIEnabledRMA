#!/usr/bin/env bash
#
# Fail when a tracked file breaks the repository's line-ending or script-mode rules.
#
# Git stores text as LF in the index; a Windows checkout may write CRLF in the working tree, which
# is why docs and workflows look CRLF here and scripts look LF. Three things are still wrong when
# they happen, and each is silent until Linux or until a hash moves:
#   - a pinned LF file (a script, a corpus article, a trial list) that holds CRLF, because a CRLF
#     shebang is a syntax error and a CRLF article changes the hash the corpus manifest records;
#   - a file with mixed line endings, because an edit that keeps one line's ending hides the rest;
#   - a script under scripts/ that is not executable in the index (except the *-lib.sh libraries
#     that are sourced), because the docs tell the operator to run it as a command.
#
# Usage:
#   scripts/check-line-endings.sh
#
# Exit: 0 when every rule holds; 1 when a file breaks one; 2 when git is missing or the directory
# is not a git checkout.
#
# Requirements: git. Reads the index with `git ls-files`, so it checks what would be committed, not
# only what this machine's checkout happens to look like. A git failure is exit 2, never an empty
# list that passes every rule.

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

command -v git >/dev/null 2>&1 || { echo "check-line-endings: git is required" >&2; exit 2; }
git rev-parse --is-inside-work-tree >/dev/null 2>&1 \
    || { echo "check-line-endings: $REPO_ROOT is not a git checkout" >&2; exit 2; }

failures=0
checked=0

report() {
    echo "check-line-endings: $1" >&2
    failures=$((failures + 1))
}

# `git ls-files --eol` prints "i/<eol> w/<eol> attr/<attrs>\t<path>".
if ! eol_list=$(git ls-files --eol); then
    echo "check-line-endings: git ls-files --eol failed" >&2
    exit 2
fi

while IFS=$'\t' read -r meta path; do
    [ -n "${path:-}" ] || continue
    [ -n "$meta" ] || continue

    index=${meta%% *}
    rest=${meta#* }
    rest=${rest#"${rest%%[![:space:]]*}"}
    work=${rest%% *}
    checked=$((checked + 1))

    if [ "$index" = "i/mixed" ] || [ "$work" = "w/mixed" ]; then
        report "$path has mixed line endings ($index $work)"
        continue
    fi

    if [ "$index" = "i/crlf" ]; then
        report "$path is stored with CRLF in the index; git stores text as LF"
        continue
    fi

    # A text file git reads as binary reports -text instead of its endings, so every rule above
    # skips it: progress.md once held a lone CR, git stopped normalising it, and a CRLF copy
    # slipped past this script. Name such a file for the suffixes kept as text here; pinned files
    # have their own rule below.
    case "$path" in
        *.md|*.sh|*.yml|*.yaml|*.json|*.cs|*.tsv|*.txt|*.csproj|*.props|*.sql|*.slnx)
            if [ "$index" = "i/-text" ] || [ "$work" = "w/-text" ]; then
                case "$meta" in
                    *"attr/text eol=lf"*|*"attr/eol=lf"*) ;;
                    *)
                        report "$path is a text file git reads as binary; check its line endings"
                        continue
                        ;;
                esac
            fi
            ;;
    esac

    pinned=0
    case "$meta" in
        *"attr/text eol=lf"*|*"attr/eol=lf"*) pinned=1 ;;
    esac
    # The pinned paths .gitattributes names explicitly, in case an attribute line is removed and
    # the file that depends on it is not.
    case "$path" in
        knowledge-base/*.md|knowledge-base/REVIEWED.sha256|mutation/trials/*.txt) pinned=1 ;;
    esac

    if [ "$pinned" = 1 ]; then
        case "$work" in
            w/lf) ;;
            w/crlf|w/mixed)
                report "$path is pinned to LF but its working tree copy is ${work#w/}"
                ;;
            w/-text)
                # verify-auth.sh carries a literal CR byte in a `$'\r'` test string, which makes git
                # call the file binary. That is not a line ending; only a file whose index copy is
                # text is a problem here.
                if [ "$index" != "i/-text" ]; then
                    report "$path is pinned to LF but git reads its working tree copy as binary"
                fi
                ;;
            *)
                report "$path is pinned to LF but its working tree copy is ${work#w/}"
                ;;
        esac
    fi
done <<< "$eol_list"

# Script mode in the index. The libraries are sourced, so they stay data; every other script under
# scripts/ is a command the docs or a workflow runs.
if ! mode_list=$(git ls-files -s -- scripts); then
    echo "check-line-endings: git ls-files -s failed" >&2
    exit 2
fi

while read -r mode hash stage path; do
    [ -n "${path:-}" ] || continue
    case "$path" in
        scripts/*.sh) ;;
        *) continue ;;
    esac

    case "${path##*/}" in
        *-lib.sh) continue ;;
    esac

    if [ "$mode" != "100755" ]; then
        report "$path is mode $mode in the index; scripts run as commands must be 100755"
    fi
done <<< "$mode_list"

if [ "$failures" -ne 0 ]; then
    echo "check-line-endings: ${failures} problem(s) found in ${checked} tracked file(s)" >&2
    exit 1
fi

echo "check-line-endings: ${checked} tracked file(s) pass the line-ending and script-mode rules"
