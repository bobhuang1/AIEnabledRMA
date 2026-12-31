#!/usr/bin/env bash
#
# Sum the per-test durations a suite log records into one measured cost per test class.
#
# Usage:
#   scripts/measure-test-classes.sh <suite-log> > scripts/test-shard-weights.tsv
#
# Input: the xUnit console output of `dotnet test` (the gate log or any run with the console
# logger). Each result line ends in a duration such as `[< 1 ms]`, `[12 ms]`, `[2 s]` or
# `[1 m 27 s]`; all three forms are read. A test under 1 ms counts as 1 ms. Only the classes of
# AIEnabledRma.Tests are measured; HybridScaleTests is excluded from sharding and gets no row.
#
# Output: a TSV with `#` comment lines naming the source log, then Class<TAB>milliseconds sorted by
# class name. TestShardTests requires a row for every test class under tests/; a class added after
# the measurement fails that test until this script is run again on a fresh suite log.
#
# Exit: 0 with the rows on stdout; 2 for bad arguments, a missing log, or a duration this script
# does not understand (a new format must fail loudly rather than turn seconds into milliseconds).

set -euo pipefail

if [ "$#" -ne 1 ]; then
    sed -n '2,/^$/p' "$0" >&2
    exit 2
fi

log=$1
if [ ! -f "$log" ]; then
    echo "measure-test-classes: $log does not exist." >&2
    exit 2
fi

printf '%s\n' \
    "# Measured per-class test time, used only to balance the CI test shards." \
    "# Source: ${log##*/} (xUnit console output, per-test durations summed per class)." \
    "# Regenerate with: scripts/measure-test-classes.sh <suite-log> > scripts/test-shard-weights.tsv" \
    "# A test under 1 ms counts as 1 ms. HybridScaleTests is excluded from sharding and has no row." \
    "# Class<TAB>milliseconds, one row per test class. TestShardTests requires every class and no stale row."

awk '
function fail(message) {
    print "measure-test-classes: " message > "/dev/stderr"
    exit 2
}
{
    sub(/\r$/, "")
    if ($0 !~ /^[[:space:]]+(Passed|Failed) AIEnabledRma\.Tests\./) {
        next
    }
    if (!match($0, /\[[^]]*\]$/)) {
        next
    }
    duration = substr($0, RSTART + 1, RLENGTH - 2)
    if (duration ~ /^< 1 ms$/) {
        ms = 1
    } else if (duration ~ /^[0-9]+ ms$/) {
        ms = duration + 0
    } else if (duration ~ /^[0-9]+ s$/) {
        ms = (duration + 0) * 1000
    } else if (duration ~ /^[0-9]+ m$/) {
        ms = (duration + 0) * 60000
    } else if (duration ~ /^[0-9]+ m [0-9]+ s$/) {
        split(duration, parts, " ")
        ms = (parts[1] + 0) * 60000 + (parts[3] + 0) * 1000
    } else {
        fail("cannot read duration \"" duration "\" on: " $0)
    }
    if (ms < 1) {
        ms = 1
    }

    line = $0
    sub(/^[[:space:]]+(Passed|Failed) /, "", line)
    split(line, fields, " ")
    name = fields[1]
    sub(/\(.*/, "", name)
    if (name !~ /^AIEnabledRma\.Tests\.[A-Za-z0-9_]+Tests\./) {
        next
    }
    split(name, parts, ".")
    class = parts[3]
    if (class == "HybridScaleTests") {
        next
    }
    total[class] += ms
    seen[class] = 1
}
END {
    for (class in seen) {
        printf "%s\t%d\n", class, total[class]
    }
}
' "$log" | sort -k1,1
