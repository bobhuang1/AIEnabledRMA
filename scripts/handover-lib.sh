#!/usr/bin/env bash
#
# Shared rules for the owner handover: the local drill list, the owner check titles, the
# progress.md heading checks, the stale-pass rule and date rules that work with GNU and BSD date.
# scripts/handover-status.sh, scripts/nightly-alert.sh, scripts/close-owner-check.sh,
# scripts/record-drill-pass.sh and scripts/handover-report.sh source this file; the tests read the
# drill list from here. The sourcing script sets REPO_ROOT first.

HANDOVER_DRILLS=(
    scripts/verify-proxy.sh
    scripts/local-owner-drill.sh
    scripts/rehearse-key-rotation.sh
    scripts/rehearse-local-registry.sh
    scripts/rehearse-dataverse.sh
    scripts/rehearse-stripe-api.sh
    scripts/release-rehearsal.sh
    scripts/restore-drill.sh
    scripts/corpus-sign.sh
)

# Parse the Owner handover check headings once: mode "titles" prints the titles in order, mode
# "count" prints how many there are. The headings must be numbered 1 to N with no gaps, because
# the callers use the number and the position as the same thing; a gap fails with exit 2 instead
# of running the wrong check.
handover_owner_check_lines() {
    local mode=$1
    awk -v mode="$mode" '
        /^## Owner handover/ { inside=1; next }
        inside && /^## / { exit }
        inside && /^### [0-9]+\. / {
            number = $2
            sub(/\.$/, "", number)
            if (number != expected + 1) {
                printf "handover-lib: owner checks must be numbered 1 to N with no gaps: expected %d, found %s\n", expected + 1, number > "/dev/stderr"
                bad = 1
                exit 2
            }
            expected++
            if (mode == "titles") {
                sub(/^### /, "")
                print
            }
        }
        END {
            if (bad) exit 2
            if (mode == "count") print expected + 0
        }
    ' "$REPO_ROOT/docs/operations.md"
}

# Print the owner check titles from the Owner handover section of docs/operations.md, in order.
handover_owner_check_titles() {
    handover_owner_check_lines titles
}

# Print how many owner checks docs/operations.md lists.
handover_owner_check_count() {
    handover_owner_check_lines count
}

# Convert a YYYY-MM-DD UTC date to seconds since the epoch. GNU date takes -d; BSD and macOS
# date take -j with a format.
handover_date_to_epoch() {
    local day=$1
    date -u -d "$day" +%s 2>/dev/null \
        || date -u -j -f '%Y-%m-%d %H:%M:%S' "$day 00:00:00" +%s 2>/dev/null
}

# Print the YYYY-MM-DD date that starts a "### " heading, or nothing when it has no valid date.
handover_heading_date() {
    local heading=${1#\#\#\# }
    local day=${heading%% *}
    if [[ "$day" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] && handover_date_to_epoch "$day" >/dev/null; then
        printf '%s\n' "$day"
    fi
}

# Format seconds since the epoch as a UTC time with the given strftime format. GNU date takes
# -d @epoch; BSD and macOS date take -r epoch.
handover_epoch_to_time() {
    local epoch=$1 format=$2
    date -u -d "@$epoch" "+$format" 2>/dev/null \
        || date -u -r "$epoch" "+$format" 2>/dev/null
}

# Print the latest "### " heading whose body says "Owner check <n> closed" (case-insensitive).
# A heading of level 1 to 3 ends the current body; only "###" headings are candidates.
handover_latest_closed_heading() {
    local file=$1 number=$2
    awk -v needle="owner check ${number} closed" '
        function check() {
            if (head != "" && index(tolower(body), needle) > 0) last = head
        }
        /^#{1,3} / { gsub(/\r$/, ""); check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; next }
        { gsub(/\r$/, ""); body = body " " $0 }
        END { check(); print last }
    ' "$file"
}

# Print the proof line of the latest "Owner check <n> closed" entry: the first list line in the
# body that names the check as closed, with the list marker removed. Print nothing when none.
handover_closed_proof() {
    local file=$1 number=$2
    awk -v needle="owner check ${number} closed" '
        function check() {
            if (head != "" && index(tolower(body), needle) > 0) proof = line_proof
        }
        /^#{1,3} / { gsub(/\r$/, ""); check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; line_proof=""; next }
        {
            gsub(/\r$/, "")
            body = body " " $0
            if (line_proof == "" && $0 ~ /^[[:space:]]*[-*][[:space:]]+/) {
                line = $0
                sub(/^[[:space:]]*[-*][[:space:]]+/, "", line)
                if (index(tolower(line), needle) > 0) line_proof = line
            }
        }
        END { check(); print proof }
    ' "$file"
}

# Print the latest "### " heading that records a pass for the drill. The drill script file name
# (with or without the scripts/ prefix) and the word "passed" must be in the same sentence
# (sentences end at a period and a space). A sentence that says the run failed, stopped, timed
# out or was not run does not count, even when it also says a partial check passed.
handover_latest_pass_heading() {
    local file=$1 drill=$2
    local name=${drill##*/}
    awk -v name="$name" '
        function check() {
            if (head == "") return
            text = tolower(body)
            n = split(text, sentences, /\.[ ]+/)
            for (i = 1; i <= n; i++) {
                s = sentences[i]
                if (index(s, tolower(name)) > 0 &&
                    s ~ /(^|[^a-z])passed([^a-z]|$)/ &&
                    s !~ /(^|[^a-z])(fail|failed|stopped|exceeded|timeout|timed out|aborted|cancelled|canceled|not[ ]+(rerun|run|pass|passed)|never[ ]+passed)([^a-z]|$)/ &&
                    s !~ /(^|[^a-z-])(skip|skipped)([^a-z-]|$)/) {
                    last = head
                    return
                }
            }
        }
        /^#{1,3} / { gsub(/\r$/, ""); check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; next }
        { gsub(/\r$/, ""); body = body " " $0 }
        END { check(); print last }
    ' "$file"
}

# Print the reason a pass heading is stale against the given day's epoch, or nothing when fresh.
# A heading older than max_age_days, undated or dated in the future is stale.
handover_pass_stale_reason() {
    local heading=$1 today_epoch=$2 max_age=${3:-30}
    local heading_date epoch age
    heading_date=$(handover_heading_date "$heading")
    if [ -n "$heading_date" ] && epoch=$(handover_date_to_epoch "$heading_date"); then
        age=$(( (today_epoch - epoch) / 86400 ))
        if [ "$age" -lt 0 ]; then
            printf 'future heading date'
        elif [ "$age" -gt "$max_age" ]; then
            printf '%s day(s) old, limit %s' "$age" "$max_age"
        fi
    else
        printf 'undated or invalid heading date'
    fi
}
