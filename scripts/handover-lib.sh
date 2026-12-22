#!/usr/bin/env bash
#
# Shared rules for the owner handover: the local drill list and the progress.md heading checks.
# scripts/handover-status.sh sources this file; the tests read the drill list from here.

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
                    s !~ /(^|[^a-z])(fail|failed|stopped|exceeded|timeout|timed out|aborted|cancelled|canceled|not[ ]+(rerun|run|pass|passed)|never[ ]+passed)([^a-z]|$)|(^|[^a-z-])(skip|skipped)([^a-z-]|$)/) {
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
