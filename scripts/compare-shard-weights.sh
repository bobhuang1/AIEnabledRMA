#!/usr/bin/env bash
#
# Compare two measured weights files of the scripts/test-shard-weights.tsv shape: one
# `Class<TAB>milliseconds` row per test class, `#` comments and blank lines ignored.
#
# Usage:
#   scripts/compare-shard-weights.sh <old.tsv> <new.tsv>
#
# Prints one row per class in class-name order: class, old ms, new ms and the ratio new/old, with
# `outlier` added when the ratio is below 0.5 or above 2.0. Then four summary lines: the totals and
# their ratio, the geometric mean of the per-class ratios, the Spearman rank correlation of the
# class order, and the outlier count. A rank correlation near 1 says the order held while the
# absolute scale moved, which is the difference between a slow host and a changed test.
#
# Exit: 0 with the rows and summary on stdout; 2 for bad arguments, a missing file, an unreadable
# or repeated row, or two files that do not hold the same set of classes.

set -euo pipefail

if [ "$#" -ne 2 ]; then
    sed -n '2,/^$/p' "$0" >&2
    exit 2
fi

old=$1
new=$2

for file in "$old" "$new"; do
    if [ ! -f "$file" ]; then
        echo "compare-shard-weights: $file does not exist." >&2
        exit 2
    fi
done

LC_ALL=C awk '
function fail(message) {
    print "compare-shard-weights: " message > "/dev/stderr"
    exit 2
}
function trim(text) {
    sub(/^[[:space:]]+/, "", text)
    sub(/[[:space:]]+$/, "", text)
    return text
}
function read_weights(file, table, order, seen,    line, parts, n) {
    while ((getline line < file) > 0) {
        line = trim(line)
        if (line == "" || line ~ /^#/) continue
        n = split(line, parts, /[[:space:]]+/)
        if (n != 2 || parts[1] !~ /^[A-Za-z0-9_]+$/ || parts[2] !~ /^[1-9][0-9]*$/) {
            fail("cannot parse weight row \"" line "\" in " file)
        }
        if (parts[1] in seen) fail(file " repeats " parts[1])
        seen[parts[1]] = 1
        table[parts[1]] = parts[2] + 0
        order[++order[0]] = parts[1]
    }
    close(file)
}
function average_rank(table, name,    value, greater, equal, k, other) {
    value = table[name]
    greater = 0
    equal = 0
    for (k = 1; k <= count; k++) {
        other = table[sorted[k]]
        if (other > value) greater++
        else if (other == value) equal++
    }
    return greater + (equal + 1) / 2
}
BEGIN {
    read_weights(ARGV[1], old_weights, old_order, old_seen)
    read_weights(ARGV[2], new_weights, new_order, new_seen)
    if (old_order[0] == 0) fail(ARGV[1] " has no weight rows")
    count = old_order[0]
    for (i = 1; i <= count; i++) {
        name = old_order[i]
        if (!(name in new_seen)) fail(ARGV[2] " has no row for " name)
    }
    if (new_order[0] != count) {
        for (i = 1; i <= new_order[0]; i++) {
            name = new_order[i]
            if (!(name in old_seen)) fail(ARGV[1] " has no row for " name)
        }
    }

    for (i = 1; i <= count; i++) sorted[i] = old_order[i]
    for (i = 2; i <= count; i++) {
        key = sorted[i]
        j = i - 1
        while (j >= 1 && sorted[j] > key) {
            sorted[j + 1] = sorted[j]
            j--
        }
        sorted[j + 1] = key
    }

    total_old = 0
    total_new = 0
    log_sum = 0
    outliers = 0
    for (i = 1; i <= count; i++) {
        name = sorted[i]
        old_ms = old_weights[name]
        new_ms = new_weights[name]
        ratio = new_ms / old_ms
        total_old += old_ms
        total_new += new_ms
        log_sum += log(ratio)
        mark = ""
        if (ratio < 0.5 || ratio > 2.0) {
            mark = " outlier"
            outliers++
        }
        printf "%-44s %9d %9d  %7.2f%s\n", name, old_ms, new_ms, ratio, mark
    }

    d2 = 0
    for (i = 1; i <= count; i++) {
        name = sorted[i]
        d = average_rank(old_weights, name) - average_rank(new_weights, name)
        d2 += d * d
    }
    rho = 1 - (6 * d2) / (count * (count * count - 1))

    printf "total old %d ms, new %d ms, ratio %.2f\n", total_old, total_new, total_new / total_old
    printf "geometric mean ratio %.2f\n", exp(log_sum / count)
    printf "rank correlation %.2f\n", rho
    printf "outliers below 0.5x or above 2.0x: %d\n", outliers
}
' "$old" "$new"
