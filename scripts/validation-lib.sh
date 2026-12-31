#!/usr/bin/env bash
#
# Shared shell validation helpers for the owner-facing scripts. Source this file; it defines
# functions only.

# True when the value is a positive base-10 integer with no leading zero and no sign.
is_positive_integer() {
    case "${1:-}" in
        ''|0*|*[!0-9]*) return 1 ;;
        *) return 0 ;;
    esac
}

# A placeholder value is never a real setting.
has_placeholder() {
    local lower=${1,,}
    case "$lower" in
        *replace-me*|*replace-with-*|*replace_me*|*change-me*|*changeme*|*your-key*|*your-secret*|*placeholder*) return 0 ;;
        *) return 1 ;;
    esac
}

is_public_hostname() {
    local host=${1:-} lower
    [ -n "$host" ] || return 1
    [[ "$host" =~ ^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$ ]] || return 1
    lower=${host,,}
    case "$lower" in
        localhost|*.localhost|example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|*.test|*.invalid|*.example) return 1 ;;
        *) return 0 ;;
    esac
}

# True when a host names a published example host or contains a placeholder marker.
is_example_host() {
    local lower=${1,,}
    case "$lower" in
        example.com|*.example.com|example.org|*.example.org|example.net|*.example.net|example.test|*.example.test|example.invalid|*.example.invalid|*.example|*replace-me*|*replace-with-*|*placeholder*) return 0 ;;
        *) return 1 ;;
    esac
}

# A published example host (RFC 2606), localhost or a placeholder is never a real endpoint.
is_example_url() {
    local url=${1:-} host lower
    host=${url#*://}
    host=${host%%/*}
    host=${host%%:*}
    host=${host#*@}
    lower=${host,,}
    case "$lower" in
        localhost|*.localhost) return 0 ;;
    esac
    is_example_host "$lower"
}

is_real_https_url() {
    local url=${1:-} host
    [[ "$url" == https://* ]] || return 1
    host=${url#*://}
    host=${host%%/*}
    host=${host%%:*}
    host=${host#*@}
    [ -n "$host" ] || return 1
    ! is_example_url "$url"
}

is_synthetic_reviewer() {
    local lower=${1,,}
    case "$lower" in
        ""|docs-team|*replace-me*|*replace-with-*|*replace_me*|*placeholder*|*example*) return 0 ;;
        *) return 1 ;;
    esac
}

# True when the file is in a git index. ls-files runs from the file's own directory, so a file
# outside a checkout is not tracked.
file_is_tracked_by_git() {
    local file=$1 dir base
    command -v git >/dev/null 2>&1 || return 1
    dir=$(cd "$(dirname "$file")" 2>/dev/null && pwd) || return 1
    base=$(basename "$file")
    git -C "$dir" ls-files --error-unmatch -- "$base" >/dev/null 2>&1
}

# True when other users (not the owner, not the group) can read, write or execute the file. A
# symlink is checked through to its target. On Windows file systems the permission bits are not
# meaningful, so the check is off there.
file_is_other_accessible() {
    local file=$1 mode
    case "$(uname -s)" in
        MINGW*|MSYS*|CYGWIN*) return 1 ;;
    esac
    mode=$(stat -L -c '%a' "$file" 2>/dev/null || stat -L -f '%Lp' "$file" 2>/dev/null) || return 1
    [ -n "$mode" ] || return 1
    case "${mode: -1}" in
        [1-7]) return 0 ;;
        *) return 1 ;;
    esac
}
