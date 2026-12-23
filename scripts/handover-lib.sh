#!/usr/bin/env bash
#
# Shared rules for the owner handover: the local drill list, the progress.md heading checks and
# the stale-pass rule. scripts/handover-status.sh and scripts/nightly-alert.sh source this file;
# the tests read the drill list from here.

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

# Print the latest "### " heading whose body says "Owner check <n> closed" (case-insensitive).
# A heading of level 1 to 3 ends the current body; only "###" headings are candidates.
handover_latest_closed_heading() {
    local file=$1 number=$2
    awk -v needle="owner check ${number} closed" '
        function check() {
            if (head != "" && index(tolower(body), needle) > 0) last = head
        }
        /^#{1,3} / { check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; next }
        { body = body " " $0 }
        END { check(); print last }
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
        /^#{1,3} / { check(); head = ($0 ~ /^### /) ? $0 : ""; body=""; next }
        { body = body " " $0 }
        END { check(); print last }
    ' "$file"
}

# Print the reason a pass heading is stale against the given day's epoch, or nothing when fresh.
# A heading older than max_age_days, undated or dated in the future is stale.
handover_pass_stale_reason() {
    local heading=$1 today_epoch=$2 max_age=${3:-30}
    local label=${heading#\#\#\# }
    local heading_date=${label%% *}
    local epoch age
    if [[ "$heading_date" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] \
        && epoch=$(date -u -d "$heading_date" +%s 2>/dev/null); then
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
