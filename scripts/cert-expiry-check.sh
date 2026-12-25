#!/usr/bin/env bash
#
# Check the TLS certificate end date for one or more hosts and warn when a certificate is near
# expiry. Caddy renews the certificates and Let's Encrypt mails the ACME address, but nothing
# else in this repository reads the end date; a failed renewal only reaches the owner through that
# mailbox. This script is the same question asked from the host data: how many days are left.
#
# Usage:
#   scripts/cert-expiry-check.sh returns.example.net mcp.example.net
#   scripts/cert-expiry-check.sh --warn-days 30 --now 1797405420 returns.example.net
#   scripts/cert-expiry-check.sh --port 8443 --warn-days 7 localhost
#
# Options:
#   --warn-days <n>   warn when a certificate has <n> or fewer days left (default 14)
#   --now <epoch>     clock in seconds since the epoch, for a deterministic run (default now)
#   --port <n>        TLS port to connect to (default 443)
#   -h, --help        show this usage
#
# Environment:
#   NOW_EPOCH         clock in seconds since the epoch when --now is not given
#
# Exit: 0 every certificate has more than warn-days left; 1 a certificate is within warn-days,
#       expired, or could not be read; 2 for bad usage or a missing openssl.
#
# Requirements: bash, openssl and a date that can parse RFC-style openssl enddate output (GNU date
# or BSD date). It opens one TLS connection per host and prints no key, token or environment value.

set -euo pipefail

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit "${1:-2}"
}

warn_days=14
now=${NOW_EPOCH:-}
port=443
hosts=()

while [ "$#" -gt 0 ]; do
    case "$1" in
        --warn-days)
            [ "$#" -ge 2 ] || usage 2
            warn_days=$2
            shift 2
            ;;
        --now)
            [ "$#" -ge 2 ] || usage 2
            now=$2
            shift 2
            ;;
        --port)
            [ "$#" -ge 2 ] || usage 2
            port=$2
            shift 2
            ;;
        -h | --help) usage 0 ;;
        --*) echo "cert-expiry-check: unknown option $1" >&2; usage 2 ;;
        *)
            hosts+=("$1")
            shift
            ;;
    esac
done

[[ "$warn_days" =~ ^[0-9]+$ ]] || { echo "cert-expiry-check: --warn-days must be a whole number" >&2; exit 2; }
[[ "$port" =~ ^[0-9]+$ ]] && [ "$port" -ge 1 ] && [ "$port" -le 65535 ] \
    || { echo "cert-expiry-check: --port must be a number from 1 to 65535" >&2; exit 2; }

if [ -z "$now" ]; then
    now=$(date -u +%s)
fi
[[ "$now" =~ ^[0-9]+$ ]] || { echo "cert-expiry-check: --now must be seconds since the epoch" >&2; exit 2; }

[ "${#hosts[@]}" -gt 0 ] || { echo "cert-expiry-check: at least one host is required" >&2; usage 2; }

for host in "${hosts[@]}"; do
    if [ -z "$host" ] || ! [[ "$host" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]]; then
        echo "cert-expiry-check: '$host' is not a host name" >&2
        exit 2
    fi
done

command -v openssl >/dev/null 2>&1 || { echo "cert-expiry-check: openssl is required" >&2; exit 2; }

# openssl prints `notAfter=Jan  5 12:00:00 2027 GMT`. GNU date takes -d; BSD date takes -j -f and
# is tried with the zone removed because it does not read the trailing GMT in every version.
cert_date_to_epoch() {
    local value=$1 normalized without_zone
    normalized=$(printf '%s' "$value" | tr -d '\r' | sed -E 's/^notAfter=//; s/[[:space:]]+/ /g; s/^ //; s/ $//')
    without_zone=${normalized% GMT}
    date -u -d "$normalized" +%s 2>/dev/null \
        || date -u -j -f '%b %d %H:%M:%S %Y' "$without_zone" +%s 2>/dev/null
}

run_s_client() {
    local host=$1
    if command -v timeout >/dev/null 2>&1; then
        printf '' | timeout 15 openssl s_client -connect "$host:$port" -servername "$host" 2>/dev/null
    else
        printf '' | openssl s_client -connect "$host:$port" -servername "$host" 2>/dev/null
    fi
}

failures=0

for host in "${hosts[@]}"; do
    enddate=$(run_s_client "$host" | openssl x509 -noout -enddate 2>/dev/null) || enddate=""

    if [ -z "$enddate" ] || ! [[ "$enddate" =~ ^notAfter= ]]; then
        printf 'FAIL  %s: could not read the certificate from %s:%s\n' "$host" "$host" "$port"
        failures=$((failures + 1))
        continue
    fi

    end_epoch=$(cert_date_to_epoch "$enddate") || end_epoch=""
    if ! [[ "$end_epoch" =~ ^-?[0-9]+$ ]]; then
        printf 'FAIL  %s: could not parse the certificate end date (%s)\n' "$host" "$enddate"
        failures=$((failures + 1))
        continue
    fi

    delta=$((end_epoch - now))
    if [ "$delta" -le 0 ]; then
        days=$(( (now - end_epoch) / 86400 ))
        printf 'FAIL  %s: certificate expired %d day(s) ago\n' "$host" "$days"
        failures=$((failures + 1))
    elif [ "$delta" -lt 86400 ]; then
        printf 'WARN  %s: certificate expires in 0 day(s)\n' "$host"
        failures=$((failures + 1))
    else
        days=$((delta / 86400))
        if [ "$days" -le "$warn_days" ]; then
            printf 'WARN  %s: certificate expires in %d day(s)\n' "$host" "$days"
            failures=$((failures + 1))
        else
            printf 'ok    %s: certificate valid for %d day(s)\n' "$host" "$days"
        fi
    fi
done

if [ "$failures" -ne 0 ]; then
    exit 1
fi
