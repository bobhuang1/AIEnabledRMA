#!/usr/bin/env bash
#
# Report a failed scheduled workflow as an issue, close that issue when the workflow recovers, and
# check that every scheduled workflow has a recent successful run. `.github/workflows/nightly-alert.yml`
# runs the first two modes after a scheduled run and the watchdog on a daily schedule. The watchdog
# checks its own scheduled workflow too, and the workflow reports its own failed watchdog run with
# `run failure` instead of watching itself through workflow_run, which would loop on every failure.
#
# Usage:
#   scripts/nightly-alert.sh run failure|timed_out|cancelled|success
#   scripts/nightly-alert.sh watchdog
#
# Environment:
#   GH_TOKEN            required; the workflow passes github.token
#   GITHUB_REPOSITORY   required; owner/name
#   GITHUB_API_URL      optional; defaults to https://api.github.com (the tests point it at a stub)
#   WORKFLOW_NAME, RUN_URL, RUN_ID, RUN_HEAD  required for `run`
#   WORKFLOW_FILE       optional; on `run success` also close the missing-run issue for this
#                       workflow file, so the scheduled watchdog clear step closes both issue
#                       titles with the same run in one step
#   NOW_EPOCH           optional; the watchdog's clock, in seconds since the epoch
#   HANDOVER_PROGRESS   optional; progress log for the watchdog's drill pass check, default
#                       progress.md at the repository root
#   RMA_WEB_HOST, RMA_MCP_HOST  optional; when set, the watchdog also checks their TLS
#                       certificates with scripts/cert-expiry-check.sh and opens one issue when a
#                       certificate is near expiry, expired or unreadable
#   CERT_WARN_DAYS      optional; warn when a certificate has this many days or fewer left (default 14)
#   CERT_EXPIRY_SCRIPT  optional; certificate check script (default scripts/cert-expiry-check.sh)
#   RMA_ALERT_WEBHOOK_URL  optional; the Alertmanager webhook receiver the host alerts use. When
#                       set, opening a new issue also posts one Alertmanager-shaped payload
#                       (RmaNightlyAlert, firing) and closing an open issue posts a resolved one.
#                       Comments on an open issue do not notify again. A URL that is not a real
#                       https URL, or a failed post, is reported as a warning and does not stop the
#                       issue from being managed.
#
# The issue is looked up by title, so one scheduled workflow has one open failure issue no matter
# how many runs fail before somebody reads it. A failed, timed-out or cancelled run opens or updates
# that issue. A success closes it with a comment naming the run. The watchdog opens a separate issue when the newest successful scheduled run is older than
# the window for that workflow, which catches a schedule that stopped running at all — the case a
# run-finished webhook can never report.

set -euo pipefail

usage() {
    printf 'usage: %s run failure|timed_out|cancelled|success | watchdog\n' "$0" >&2
    exit 2
}

MODE=${1:-}
CONCLUSION=${2:-}

case "$MODE" in
    run)
        case "$CONCLUSION" in
            failure|timed_out|cancelled|success) ;;
            *) usage ;;
        esac
        ;;
    watchdog) ;;
    -h|--help) usage ;;
    *) usage ;;
esac

: "${GITHUB_REPOSITORY:?set GITHUB_REPOSITORY}"
: "${GH_TOKEN:?set GH_TOKEN}"

command -v curl >/dev/null 2>&1 || { echo "nightly-alert: curl is required" >&2; exit 2; }
command -v perl >/dev/null 2>&1 || { echo "nightly-alert: perl is required" >&2; exit 2; }

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# shellcheck source=scripts/handover-lib.sh
. "$REPO_ROOT/scripts/handover-lib.sh"
# shellcheck source=scripts/validation-lib.sh
. "$REPO_ROOT/scripts/validation-lib.sh"
# shellcheck source=scripts/alert-payload-lib.sh
. "$REPO_ROOT/scripts/alert-payload-lib.sh"

API_BASE=${GITHUB_API_URL:-https://api.github.com}
API="${API_BASE%/}/repos/${GITHUB_REPOSITORY}"

auth=(-H "Authorization: Bearer ${GH_TOKEN}" -H "Accept: application/vnd.github+json")

api_get() {
    curl -fsSL "${auth[@]}" "$1"
}

api_post() {
    curl -fsSL -X POST "${auth[@]}" -H "Content-Type: application/json" \
        "$1" --data-binary "$2" >/dev/null
}

api_patch() {
    curl -fsSL -X PATCH "${auth[@]}" -H "Content-Type: application/json" \
        "$1" --data-binary "$2" >/dev/null
}

# A JSON object from key/value arguments. The values stay in argv, never in generated source, so
# a run URL or a comment body cannot become code.
json_from_pairs() {
    perl -MJSON::PP -e '
        my %h;
        while (@ARGV) {
            my $k = shift @ARGV;
            my $v = shift @ARGV;
            $h{$k} = defined $v ? $v : "";
        }
        print JSON::PP->new->utf8->encode(\%h);
    ' -- "$@"
}

# One Alertmanager-shaped payload per alert change, built by the same helper the host alerts use,
# so a receiver built for the Prometheus alerts needs no second parser. The fingerprint comes from
# the issue title, so two different alerts get two fingerprints and a firing/resolved pair for one
# title shares one. It never prints the URL: the URL can be a credential.
notify_webhook() {
    local status=$1 title=$2 body=$3
    local url=${RMA_ALERT_WEBHOOK_URL:-}
    local payload

    [ -n "$url" ] || return 0

    if ! alert_url_allowed "$url"; then
        echo "nightly-alert: warning: RMA_ALERT_WEBHOOK_URL is not a real https URL; no webhook sent." >&2
        return 0
    fi

    if ! payload=$(alert_payload_json "$status" RmaNightlyAlert warning nightly-alert github-actions \
        "$title" "$title" "$body"); then
        echo "nightly-alert: warning: the alert webhook could not be built for '${title}'." >&2
        return 0
    fi

    if ! alert_post_webhook "$url" "$payload" 15; then
        echo "nightly-alert: warning: the alert webhook could not be sent for '${title}'." >&2
    fi
}

find_issue() {
    local title=$1 page=1 listing count found
    # Read every page of open issues, not only the first 100: a busy repository pushes an old failure
    # issue onto page 2, and finding nothing there would open a duplicate issue.
    while [ "$page" -le 50 ]; do
        listing=$(api_get "${API}/issues?state=open&per_page=100&page=${page}")
        found=$(printf '%s' "$listing" | TITLE="$title" perl -MJSON::PP -e '
            local $/;
            my $data = JSON::PP->new->utf8->decode(<STDIN>);
            for my $issue (@$data) {
                if (($issue->{title} // "") eq $ENV{TITLE}) {
                    print $issue->{number};
                    last;
                }
            }
        ')
        if [ -n "$found" ]; then
            printf '%s' "$found"
            return 0
        fi
        count=$(printf '%s' "$listing" | perl -MJSON::PP -e '
            local $/;
            my $data = JSON::PP->new->utf8->decode(<STDIN>);
            print scalar(@$data);
        ')
        [ "${count:-0}" -lt 100 ] && return 0
        page=$((page + 1))
    done
    return 0
}

open_or_comment() {
    local title=$1 body=$2 existing
    existing=$(find_issue "$title")

    if [ -n "$existing" ]; then
        api_post "${API}/issues/${existing}/comments" "$(json_from_pairs body "$body")"
        echo "commented on issue #${existing}: ${title}"
    else
        api_post "${API}/issues" "$(json_from_pairs title "$title" body "$body")"
        echo "opened issue: ${title}"
        notify_webhook firing "$title" "$body"
    fi
}

close_if_open() {
    local title=$1 body=$2 existing
    existing=$(find_issue "$title")

    if [ -z "$existing" ]; then
        echo "no open issue: ${title}"
        return 0
    fi

    api_post "${API}/issues/${existing}/comments" "$(json_from_pairs body "$body")"
    api_patch "${API}/issues/${existing}" "$(json_from_pairs state closed state_reason completed)"
    echo "closed issue #${existing}: ${title}"
    notify_webhook resolved "$title" "$body"
}

check_local_drill_passes() {
    local now=$1
    local progress=${HANDOVER_PROGRESS:-$REPO_ROOT/progress.md}
    local log_name=${HANDOVER_PROGRESS:-progress.md}
    local title="Local drill pass stale: ${log_name}"
    local today today_epoch drill heading label reason body
    local stale_count=0 stale_lines="" drill_count=${#HANDOVER_DRILLS[@]}
    today=$(handover_epoch_to_time "$now" '%F' || date -u +%F)
    today_epoch=$(handover_date_to_epoch "$today")

    if [ ! -f "$progress" ]; then
        open_or_comment "$title" "$(printf '%s\n' \
            "The local drill pass record '${log_name}' is missing." \
            "" \
            "Run scripts/local-owner-drill.sh and paste the ready entry into ${log_name}.")"
        return
    fi

    for drill in "${HANDOVER_DRILLS[@]}"; do
        heading=$(handover_latest_pass_heading "$progress" "$drill")
        if [ -z "$heading" ]; then
            stale_count=$((stale_count + 1))
            stale_lines="${stale_lines}- ${drill}: no recorded pass
"
            continue
        fi
        label=${heading#\#\#\# }
        reason=$(handover_pass_stale_reason "$heading" "$today_epoch")
        if [ -n "$reason" ]; then
            stale_count=$((stale_count + 1))
            stale_lines="${stale_lines}- ${drill}: ${reason} (${label})
"
        fi
    done

    if [ "$stale_count" -gt 0 ]; then
        body=$(printf '%s\n' \
            "The local drill pass record in '${log_name}' is missing or stale." \
            "" \
            "${stale_lines}" \
            "Run scripts/local-owner-drill.sh and paste the ready entry into ${log_name} so" \
            "scripts/handover-status.sh records a fresh pass within 30 days.")
        open_or_comment "$title" "$body"
        return
    fi

    close_if_open "$title" "$(printf '%s\n' \
        "Every local drill in '${log_name}' has a fresh recorded pass and the stale-pass alert is cleared." \
        "" \
        "- Drills: ${drill_count}" \
        "- Checked: ${today}")"
    printf 'ok    handover local drills: fresh pass recorded for all %d drill(s).\n' "$drill_count"
}

check_certificate_expiry() {
    local now=$1
    local warn_days=${CERT_WARN_DAYS:-14}
    local script=${CERT_EXPIRY_SCRIPT:-$REPO_ROOT/scripts/cert-expiry-check.sh}
    local hosts=() host
    local title="TLS certificate expiring or unreadable"

    for host in "${RMA_WEB_HOST:-}" "${RMA_MCP_HOST:-}"; do
        [ -n "$host" ] || continue
        case " ${hosts[*]-} " in *" $host "*) continue ;; esac
        hosts+=("$host")
    done

    if [ "${#hosts[@]}" -eq 0 ]; then
        return 0
    fi

    local output status=0 checked lead
    checked=$(handover_epoch_to_time "$now" '%Y-%m-%dT%H:%M:%SZ' || date -u +%Y-%m-%dT%H:%M:%SZ)
    output=$("$script" --now "$now" --warn-days "$warn_days" "${hosts[@]}" 2>&1) || status=$?

    if [ "$status" -eq 0 ]; then
        close_if_open "$title" "$(printf '%s\n' \
            "Every checked TLS certificate has more than ${warn_days} day(s) left." \
            "" \
            "- Hosts: ${hosts[*]}" \
            "- Checked: ${checked}" \
            "" \
            "$output")"
        printf 'ok    TLS certificates: more than %d day(s) left for %s.\n' "$warn_days" "${hosts[*]}"
        return 0
    fi

    lead="A TLS certificate is expiring or could not be checked."
    if [ "$status" -eq 2 ]; then
        lead="The TLS certificate check could not run (exit 2)."
    fi

    open_or_comment "$title" "$(printf '%s\n' \
        "$lead" \
        "" \
        "- Hosts: ${hosts[*]}" \
        "- Warn limit: ${warn_days} day(s)" \
        "- Checked: ${checked}" \
        "" \
        "$output")"
    printf 'certificates: %s\n' "$lead"
}

run_mode() {
    : "${WORKFLOW_NAME:?set WORKFLOW_NAME}"
    local title="Scheduled run failed: ${WORKFLOW_NAME}"
    local lead
    local body

    if [ "$CONCLUSION" != success ]; then
        : "${RUN_URL:?set RUN_URL}"
        : "${RUN_ID:?set RUN_ID}"
        : "${RUN_HEAD:?set RUN_HEAD}"
        case "$CONCLUSION" in
            failure) lead="The scheduled workflow '${WORKFLOW_NAME}' failed." ;;
            timed_out) lead="The scheduled workflow '${WORKFLOW_NAME}' timed out." ;;
            cancelled) lead="The scheduled workflow '${WORKFLOW_NAME}' was cancelled." ;;
        esac
    else
        lead="The scheduled workflow '${WORKFLOW_NAME}' succeeded and the failure is cleared."
    fi

    body=$(printf '%s\n' \
        "$lead" \
        "" \
        "- Outcome: ${CONCLUSION}" \
        "- Run: ${RUN_URL:-unknown}" \
        "- Run id: ${RUN_ID:-unknown}" \
        "- Commit: ${RUN_HEAD:-unknown}" \
        "- Time: $(date -u +%Y-%m-%dT%H:%M:%SZ)")

    if [ "$CONCLUSION" != success ]; then
        open_or_comment "$title" "$body"
    else
        close_if_open "$title" "$body"

        # After a failed watchdog day, the next watchdog run can open the watching side's own
        # missing-run issue before this clear step runs. Clear both titles in the same run so the
        # issue is not left open for a day while the workflow is healthy again.
        if [ -n "${WORKFLOW_FILE:-}" ]; then
            close_if_open "Scheduled run missing: ${WORKFLOW_FILE}" "$(printf '%s\n' \
                "The scheduled workflow '${WORKFLOW_NAME}' succeeded and the missing-run alert is cleared." \
                "" \
                "- Workflow: ${WORKFLOW_FILE}" \
                "- Run: ${RUN_URL:-unknown}" \
                "- Time: $(date -u +%Y-%m-%dT%H:%M:%SZ)")"
        fi
    fi
}

watchdog_mode() {
    local now=${NOW_EPOCH:-$(date -u +%s)}
    local event_name=${EVENT_NAME:-${GITHUB_EVENT_NAME:-}}
    local failures=0
    # The GitHub API addresses a workflow by its file name, so the suffix is part of the name.
    local checks=(
        "restore-drill-scheduled.yml:26"
        # Weekly on Wednesday 05:17 UTC: 168 hours plus 24 hours of slack gives the 192-hour limit.
        "local-rehearsals-scheduled.yml:192"
        "mutation.yml:26"
        "mutation-trials-scheduled.yml:26"
        "hybrid-scale-scheduled.yml:26"
        "browser-test-scheduled.yml:192"
        "dependency-audit-scheduled.yml:192"
        # Weekly on Monday 04:23 UTC: 168 hours plus 24 hours of slack gives the 192-hour limit.
        "codeql.yml:192"
        # The watchdog's own daily run at 07:17 UTC: 24 hours plus 2 hours of slack gives the
        # 26-hour limit. A failed run is reported by the failure step in nightly-alert.yml; a run
        # that never started is reported here the next time the watchdog runs.
        "nightly-alert.yml:26"
    )

    local entry name max_hours max_seconds title runs latest epoch url created age detail body
    for entry in "${checks[@]}"; do
        name=${entry%%:*}
        max_hours=${entry##*:}
        max_seconds=$((max_hours * 3600))
        title="Scheduled run missing: ${name}"

        # On a scheduled run of this workflow, the clear step in the job closes both titles with
        # this run right after the check, so the self check would only open the missing-run issue
        # and then close it in the same run. A manual run still checks the schedule itself,
        # because no clear step runs there.
        if [ "$name" = "nightly-alert.yml" ] && [ "$event_name" = "schedule" ]; then
            continue
        fi

        if ! runs=$(api_get "${API}/actions/workflows/${name}/runs?event=schedule&per_page=30"); then
            echo "FAIL  could not read scheduled runs for ${name}" >&2
            failures=$((failures + 1))
            continue
        fi

        latest=$(printf '%s' "$runs" | perl -MJSON::PP -MTime::Local=timegm -e '
            local $/;
            my $data = JSON::PP->new->utf8->decode(<STDIN>);
            my ($best, $best_url, $best_created);

            for my $run (@{$data->{workflow_runs} // []}) {
                next unless (($run->{conclusion} // "") eq "success");
                my $created = $run->{created_at} // "";
                next unless $created =~ /^(\d{4})-(\d\d)-(\d\d)T(\d\d):(\d\d):(\d\d)Z$/;
                my $epoch = timegm($6, $5, $4, $3, $2 - 1, $1);

                if (!defined $best || $epoch > $best) {
                    $best = $epoch;
                    $best_url = $run->{html_url} // "";
                    $best_created = $created;
                }
            }

            print "$best|$best_url|$best_created" if defined $best;
        ')

        if [ -z "$latest" ]; then
            body=$(printf '%s\n' \
                "The scheduled workflow '${name}' has no successful scheduled run." \
                "" \
                "Expected at least one success every ${max_hours} hour(s). Check the workflow's" \
                "schedule in the Actions tab; a disabled schedule or a removed trigger looks the" \
                "same as a quiet night to every run-finished alert.")
            open_or_comment "$title" "$body"
            continue
        fi

        IFS='|' read -r epoch url created <<<"$latest"
        age=$((now - epoch))

        if [ "$age" -gt "$max_seconds" ]; then
            detail="last success was ${created} (${age} s ago), older than ${max_hours} hour(s)."
            body=$(printf '%s\n' \
                "The scheduled workflow '${name}' has no recent successful run." \
                "" \
                "- Last success: ${url:-unknown} at ${created}" \
                "- Limit: every ${max_hours} hour(s)" \
                "- Time: $(handover_epoch_to_time "$now" '%Y-%m-%dT%H:%M:%SZ' || date -u +%Y-%m-%dT%H:%M:%SZ)")
            open_or_comment "$title" "$body"
            continue
        fi

        detail="last success was ${created} (${age} s ago)."
        body=$(printf '%s\n' \
            "The scheduled workflow '${name}' has a recent successful run and the missing-run alert is cleared." \
            "" \
            "- Last success: ${url:-unknown} at ${created}")

        close_if_open "$title" "$body"
        printf 'ok    %s: %s\n' "$name" "$detail"
    done

    check_local_drill_passes "$now"
    check_certificate_expiry "$now"

    if [ "$failures" -ne 0 ]; then
        exit 1
    fi
}

if [ "$MODE" = run ]; then
    run_mode
else
    watchdog_mode
fi
