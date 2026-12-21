#!/usr/bin/env bash
#
# Shared shell validation helpers for the owner-facing scripts. Source this file; it defines
# functions only.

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
