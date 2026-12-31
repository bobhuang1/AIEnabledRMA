#!/usr/bin/env bash
#
# Prints the VSTest filter for one shard of the test suite.
#
# The ci.yml test shards call this once per job to turn the output of `dotnet test --list-tests`
# into a filter such as
#   FullyQualifiedName~AIEnabledRma.Tests.FooTests|FullyQualifiedName~AIEnabledRma.Tests.BarTests
# Every test class goes to exactly one shard. HybridScaleTests is left out: it builds a corpus far
# larger than the service database and is run by name, not by the per-change gate.
#
# Usage:
#   dotnet test tests/AIEnabledRma.Tests/AIEnabledRma.Tests.csproj --no-build --list-tests |
#       scripts/test-shard.sh <shard> <count>
#   scripts/test-shard.sh <shard> <count> list-tests.log [weights.tsv]
#
# <shard> is 1..count. With a weights file, each class is weighted by its measured cost in that
# file (Class<TAB>milliseconds, as scripts/test-shard-weights.tsv records); a class with no row is
# weighted by its listed test count instead, which is the old balance. Without a weights file every
# class is weighted by its listed method count. Classes are ordered by weight (largest first), then
# by class name, and each one is placed on the shard with the least weight so far; a tie goes to
# the lowest shard number. The output is deterministic.
#
# Exit: 0 with the filter on one line; 2 for bad arguments, a missing list or weights file, a
# malformed weight row, or a list with no test names.

set -euo pipefail

usage() {
    sed -n '2,/^$/p' "$0" >&2
    exit 2
}

if [ "$#" -lt 2 ] || [ "$#" -gt 4 ]; then
    usage
fi

shard=$1
count=$2

if ! [[ "$shard" =~ ^[1-9][0-9]*$ ]] || ! [[ "$count" =~ ^[1-9][0-9]*$ ]]; then
    echo "test-shard: shard and count must be positive integers." >&2
    exit 2
fi

if [ "$shard" -gt "$count" ]; then
    echo "test-shard: shard $shard is greater than count $count." >&2
    exit 2
fi

weights_file=${4:-}
declare -A weights=()

if [ -n "$weights_file" ]; then
    if [ ! -f "$weights_file" ]; then
        echo "test-shard: $weights_file does not exist." >&2
        exit 2
    fi

    while IFS= read -r raw || [ -n "$raw" ]; do
        line=${raw%$'\r'}
        line=${line#"${line%%[![:space:]]*}"}
        line=${line%"${line##*[![:space:]]}"}
        [ -n "$line" ] || continue
        case "$line" in
            \#*) continue ;;
        esac

        if [[ ! "$line" =~ ^([A-Za-z0-9_]+)[[:space:]]+([1-9][0-9]*)$ ]]; then
            echo "test-shard: cannot parse weight row '$line'; expected Class<TAB>milliseconds." >&2
            exit 2
        fi

        weights["${BASH_REMATCH[1]}"]=${BASH_REMATCH[2]}
    done < "$weights_file"
fi

if [ "$#" -ge 3 ]; then
    if [ ! -f "$3" ]; then
        echo "test-shard: $3 does not exist." >&2
        exit 2
    fi

    exec < "$3"
fi

declare -A methods=()
total=0

while IFS= read -r raw || [ -n "$raw" ]; do
    line=${raw%$'\r'}
    # Trim leading and trailing whitespace; the list-tests output indents each test name.
    line="${line#"${line%%[![:space:]]*}"}"
    line="${line%"${line##*[![:space:]]}"}"
    [ -n "$line" ] || continue

    # A theory's listed name may carry its arguments after '('; the fully qualified method name is
    # what comes before it.
    line=${line%%(*}

    # Keep only dotted identifiers: at least Namespace.Class.Method. Header lines such as
    # "The following Tests are available:" and "Test run for ..." contain spaces and fail this.
    if ! [[ "$line" =~ ^[A-Za-z_][A-Za-z0-9_+]*\.[A-Za-z0-9_+]+(\.[A-Za-z0-9_+]+)+$ ]]; then
        # A line with no spaces is not a header: it is a test name this script cannot place.
        # Refuse it instead of dropping the class from every shard without a signal.
        if ! [[ "$line" =~ [[:space:]] ]]; then
            echo "test-shard: cannot parse test name '$line'." >&2
            exit 2
        fi
        continue
    fi

    class=${line%.*}
    if [ "${class##*.}" = "HybridScaleTests" ]; then
        continue
    fi

    methods["$class"]=$(( ${methods["$class"]:-0} + 1 ))
    total=$((total + 1))
done

if [ "$total" -eq 0 ]; then
    echo "test-shard: no test names were read from the list." >&2
    exit 2
fi

# Largest weights first, then by name, so the greedy balance below is deterministic.
ordered=$(
    for class in "${!methods[@]}"; do
        simple=${class##*.}
        weight=${weights["$simple"]:-${methods[$class]}}
        printf '%d %s\n' "$weight" "$class"
    done | sort -k1,1nr -k2,2
)

declare -a loads=()
declare -a assigned=()
for ((i = 0; i < count; i++)); do
    loads[$i]=0
    assigned[$i]=""
done

while IFS= read -r entry; do
    [ -n "$entry" ] || continue
    weight=${entry%% *}
    class=${entry#* }

    best=0
    for ((i = 1; i < count; i++)); do
        if [ "${loads[$i]}" -lt "${loads[$best]}" ]; then
            best=$i
        fi
    done

    loads[$best]=$(( loads[$best] + weight ))
    if [ -z "${assigned[$best]}" ]; then
        assigned[$best]=$class
    else
        assigned[$best]="${assigned[$best]}"$'\n'"$class"
    fi
done <<< "$ordered"

index=$((shard - 1))
if [ -z "${assigned[$index]}" ]; then
    echo "test-shard: shard $shard of $count received no test classes." >&2
    exit 2
fi

first=1
while IFS= read -r class; do
    [ -n "$class" ] || continue
    if [ "$first" -eq 1 ]; then
        printf 'FullyQualifiedName~%s' "$class"
        first=0
    else
        printf '|FullyQualifiedName~%s' "$class"
    fi
done <<< "${assigned[$index]}"
printf '\n'
