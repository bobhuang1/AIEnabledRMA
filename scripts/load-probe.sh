#!/usr/bin/env bash
#
# Puts a fixed burst of requests on one URL and reports the latency and the statuses it got back.
#
# Why a script rather than a load generator: the number this deployment needs first is not a capacity
# curve, it is one fact - what a burst does to the write limit and to the response time of the
# endpoints a customer touches. A generator with a scenario file answers that only after somebody
# learns its language; this answers it with the tools the runbook already assumes, and its output is
# three lines that can go in a plan.
#
# Read the numbers with the limit in mind. The web host allows 30 writes a minute per address
# (its own limiter), so a burst of GETs measures the read path and a burst of POSTs measures the
# limiter as much as the server. Both are useful; they are different questions.
#
# Usage:
#   scripts/load-probe.sh --url https://returns.example.com/health/ready --requests 100 --concurrency 10
#   scripts/load-probe.sh --url ... --method POST --body '{}' --header 'Content-Type: application/json'
#
# Options:
#   --url URL           the endpoint. Required.
#   --requests N        how many requests in total, default 50.
#   --concurrency C     how many run at once, default 5.
#   --method M          GET by default.
#   --body TEXT         request body, for a method that takes one.
#   --header 'K: V'     a header; repeat the option for more than one.
#
# Environment:
#   TIMEOUT_SECONDS     per-request timeout, default 15.
#
# Requirements: curl, awk, sort. It writes its samples to a temporary directory and removes it.

set -euo pipefail

url=""
requests=50
concurrency=5
method=GET
body=""
headers=()

usage() {
    printf 'usage: %s --url URL [--requests N] [--concurrency C] [--method M] [--body TEXT] [--header "K: V"]...\n' "$0" >&2
    exit 2
}

while [ $# -gt 0 ]; do
    case "$1" in
        --url|--requests|--concurrency|--method|--body|--header)
            [ "$#" -ge 2 ] || usage
            case "$1" in
                --url) url=$2 ;;
                --requests) requests=$2 ;;
                --concurrency) concurrency=$2 ;;
                --method) method=$2 ;;
                --body) body=$2 ;;
                --header) headers+=(-H "$2") ;;
            esac
            shift 2
            ;;
        -h|--help) usage ;;
        *) usage ;;
    esac
done

[ -n "$url" ] || usage

case "$requests" in ''|*[!0-9]*) printf 'load-probe: --requests must be a number\n' >&2; exit 2 ;; esac
case "$concurrency" in ''|*[!0-9]*) printf 'load-probe: --concurrency must be a number\n' >&2; exit 2 ;; esac
[ "$requests" -ge 1 ] && [ "$concurrency" -ge 1 ] || { printf 'load-probe: counts must be positive\n' >&2; exit 2; }

timeout=${TIMEOUT_SECONDS:-15}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# One file per worker, appending "seconds status" per request: no locking, and a worker that dies
# takes only its own samples with it.
worker() {
    local id=$1 n=$2 out="$work/worker-$1.txt"
    : >"$out"

    for _ in $(seq 1 "$n"); do
        curl -sS --max-time "$timeout" -o /dev/null \
            -w '%{time_total} %{http_code}\n' \
            -X "$method" "${headers[@]}" ${body:+--data "$body"} "$url" >>"$out" 2>/dev/null \
            || printf '0.000 000\n' >>"$out"
    done
}

per_worker=$((requests / concurrency))
spare=$((requests % concurrency))

for worker_id in $(seq 1 "$concurrency"); do
    n=$per_worker
    if [ "$worker_id" -le "$spare" ]; then
        n=$((n + 1))
    fi

    if [ "$n" -gt 0 ]; then
        worker "$worker_id" "$n" &
    fi

done

wait

cat "$work"/worker-*.txt >"$work/samples.txt" 2>/dev/null || true
total=$(grep -c . "$work/samples.txt" || true)

if [ "${total:-0}" -eq 0 ]; then
    printf 'load-probe: no request completed against %s\n' "$url" >&2
    exit 1
fi

printf '== %d request(s) to %s (%s, concurrency %d)\n\n' "$total" "$url" "$method" "$concurrency"

# Seconds, sorted, so the percentiles are a line lookup rather than an average of averages.
cut -d' ' -f1 "$work/samples.txt" | sort -n >"$work/times.txt"

percentile() {
    local pct=$1
    local index
    index=$(awk -v p="$pct" -v n="$total" 'BEGIN { i = int((p / 100) * n); if (i < 1) i = 1; if (i > n) i = n; print i }')
    sed -n "${index}p" "$work/times.txt"
}

printf 'latency   p50 %ss   p95 %ss   max %ss\n' \
    "$(percentile 50)" "$(percentile 95)" "$(sed -n "${total}p" "$work/times.txt")"

printf 'statuses  '
cut -d' ' -f2 "$work/samples.txt" | sort | uniq -c | awk '{ printf "%s %s  ", $2, $1 }'
printf '\n'

# A 429 is the limiter doing its job and is reported apart from a 5xx, which is the server failing.
throttled=$(grep -c ' 429$' "$work/samples.txt" || true)
errors=$(grep -cE ' 5[0-9][0-9]$' "$work/samples.txt" || true)

printf 'summary   %s throttled (429), %s failed (5xx)\n' "${throttled:-0}" "${errors:-0}"

if [ "${errors:-0}" -ne 0 ]; then
    exit 1
fi
