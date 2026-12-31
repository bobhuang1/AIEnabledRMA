#!/usr/bin/env bash
#
# Host-wide lock for `scripts/verify-all.sh`: one gate run per machine at a time, because each run
# creates the same container and network names. Source this file; it defines functions only.
#
# The lock is a directory with an `owner` file holding the PID and a `start` file holding the
# kernel start time of that process when /proc is available. A lock left by a killed process is
# taken over when its PID is gone, its owner file never appeared, or, when /proc is readable, the
# PID now belongs to a different process.

# Print the kernel start time of a process, or nothing when /proc is not available. A recycled
# PID has a different start time, so a stale lock cannot be kept alive by an unrelated process.
# RMA_GATE_PROC_ROOT changes the proc lookup folder for tests, so the fallback without /proc can
# be exercised on a Linux host; leave it unset in normal use.
gate_process_start_marker() {
    local pid=$1 stat proc_root=${RMA_GATE_PROC_ROOT:-/proc}
    [ -r "$proc_root/$pid/stat" ] || return 0
    stat=$(cat "$proc_root/$pid/stat" 2>/dev/null) || return 0
    stat=${stat##*) }
    printf '%s' "$stat" | awk '{ print $20 }'
}

# Print a short, docker-name-safe token for a lock path. A run with a non-default lock path adds
# this token to its container and network names, so two runs with different lock paths cannot
# remove each other's containers.
gate_lock_name_suffix() {
    local text=$1
    if command -v sha256sum >/dev/null 2>&1; then
        printf '%s' "$text" | sha256sum | awk '{ print substr($1, 1, 12) }'
    elif command -v shasum >/dev/null 2>&1; then
        printf '%s' "$text" | shasum -a 256 | awk '{ print substr($1, 1, 12) }'
    else
        printf '%s' "$text" | cksum | awk '{ print $1 }'
    fi
}

# Take the lock directory or exit 1 with a message.
gate_acquire_lock() {
    local lock_dir=$1
    if ! mkdir -p "$(dirname "$lock_dir")" 2>/dev/null; then
        printf 'FAIL  cannot create the lock folder for %s\n' "$lock_dir" >&2
        exit 1
    fi
    local attempt owner recorded current stale
    for attempt in 1 2 3 4; do
        if mkdir "$lock_dir" 2>/dev/null; then
            printf '%s\n' "$$" > "$lock_dir/owner"
            gate_process_start_marker "$$" > "$lock_dir/start"
            return 0
        fi
        owner=""
        if [ -f "$lock_dir/owner" ]; then
            owner=$(cat "$lock_dir/owner" 2>/dev/null || true)
        fi
        case "$owner" in
            ''|*[!0-9]*)
                if [ "$attempt" -lt 3 ]; then
                    sleep 1
                    continue
                fi
                # The owner file never appeared or holds no PID: a run died between taking the
                # lock and writing its owner. Remove the folder and try again.
                rm -rf "$lock_dir" 2>/dev/null || true
                continue
                ;;
        esac
        stale=0
        if kill -0 "$owner" 2>/dev/null; then
            recorded=""
            if [ -f "$lock_dir/start" ]; then
                recorded=$(cat "$lock_dir/start" 2>/dev/null || true)
            fi
            if [ -n "$recorded" ]; then
                current=$(gate_process_start_marker "$owner")
                if [ -n "$current" ] && [ "$current" != "$recorded" ]; then
                    stale=1
                fi
            fi
            if [ "$stale" = 0 ]; then
                printf 'FAIL  another verify-all run is active (process %s, lock %s).\n' "$owner" "$lock_dir" >&2
                exit 1
            fi
        fi
        rm -rf "$lock_dir" 2>/dev/null || true
    done
    printf 'FAIL  another verify-all run holds the lock: %s\n' "$lock_dir" >&2
    exit 1
}

# Remove the lock only when this process owns it.
gate_release_lock() {
    local lock_dir=$1
    if [ -f "$lock_dir/owner" ] && [ "$(cat "$lock_dir/owner" 2>/dev/null || true)" = "$$" ]; then
        rm -rf "$lock_dir" 2>/dev/null || true
    fi
}
