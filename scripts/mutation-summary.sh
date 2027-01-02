#!/usr/bin/env bash
#
# Prints the budget counts and a README sentence template for one project from two mutation
# reports that agree mutant for mutant, so a budget is copied from the reports instead of added up
# by hand.
#
# Usage:
#   scripts/mutation-summary.sh <first> <second> <project> [measured-date]
#
# <first> and <second> are report trees laid out as MUTATION_REPORTS leaves them:
# <tree>/<project>/*.json. The measured date defaults to today in UTC. Timeout counts shown come
# from the first report; agreement compares detection class, not timeout status.
#
# Exit status:
#   0  the reports agree and the summary printed
#   1  the reports disagree, a report is missing, or the counts cannot be read
#   2  the arguments are wrong

set -euo pipefail

REPO_ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
cd "$REPO_ROOT"

if [ "$#" -lt 3 ] || [ "$#" -gt 4 ]; then
    awk 'NR > 1 && /^#/ { print; next } NR > 1 { exit }' "$0" >&2
    exit 2
fi

FIRST=$1
SECOND=$2
PROJECT=$3
MEASURED=${4:-$(date -u +%F)}

if ! summary=$(perl scripts/mutation-report.pl summary "$FIRST" "$SECOND" "$PROJECT" 2>&1); then
    printf '%s\n' "$summary" >&2
    exit 1
fi

row=""
survivors=""
while IFS= read -r line; do
    case "$line" in
        'count|'*) row=${line#count|} ;;
        'survivor|'*) survivors+="${line#survivor|}"$'\n' ;;
    esac
done <<<"$summary"

if [ -z "$row" ]; then
    printf 'mutation-summary: the report reader printed no count row\n' >&2
    exit 1
fi

IFS='|' read -r survived detected timedout no_coverage mutants <<<"$row"

STRYKER=$(perl -0ne 'print $1 if /"dotnet-stryker"\s*:\s*\{[^}]*?"version"\s*:\s*"([^"]+)"/s' .config/dotnet-tools.json)

printf 'baseline counts for %s:\n' "$PROJECT"
printf '  measured=%s\n' "$MEASURED"
printf '  stryker=%s\n' "${STRYKER:-unknown}"
printf '  mutants=%s\n' "$mutants"
printf '  detected=%s\n' "$detected"
printf '  survivors=%s\n' "$survived"
printf '  noCoverage=%s\n' "$no_coverage"

printf 'survivingMutants:\n'
printf '%s' "$survivors" | sed 's/^/  /'

timed_out=""
if [ "$timedout" -gt 0 ]; then
    timed_out=" ($timedout of them by timing out)"
fi

if [ "$survived" -eq 0 ]; then
    surviving_words="none surviving"
    allowed_words="no survivors"
else
    surviving_words="$survived surviving"
    if [ "$survived" -eq 1 ]; then
        allowed_words="1 survivor"
    else
        allowed_words="$survived survivors"
    fi
fi

printf 'readme:\n'
printf '`%s` is measured on %s from two consecutive runs of its own at the pinned Stryker %s whose reports agree mutant for mutant: **%s mutants tested, %s detected%s, %s and none that no test executed**. Its budget is therefore %s mutants with %s allowed.\n' \
    "$PROJECT" "$MEASURED" "${STRYKER:-unknown}" "$mutants" "$detected" "$timed_out" "$surviving_words" "$mutants" "$allowed_words"
