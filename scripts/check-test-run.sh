#!/usr/bin/env bash
# Checks a finished test run: fails on skipped tests in CI, and when too few new or changed lines are covered.
# Usage: check-test-run.sh <results directory> [minimum percent]
# Without a minimum, only skipped tests are checked. Run from the root of the source tree that was tested.
set -euo pipefail
export LC_ALL=C

if [ $# -lt 1 ] || [ $# -gt 2 ]; then
    echo "Usage: check-test-run.sh <results directory> [minimum percent]" >&2
    exit 2
fi
results=$1
if [ ! -d "$results" ]; then
    echo "Results directory not found: $results" >&2
    exit 2
fi
minimum=${2:-}
if [ -n "$minimum" ] && ! [[ $minimum =~ ^[0-9]+$ ]]; then
    echo "The minimum percent must be a whole number: $minimum" >&2
    exit 2
fi

failed=0
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

finish() {
    if [ "$failed" -eq 1 ]; then echo FAILED; else echo PASSED; fi
    exit "$failed"
}

# Skipped tests: any outcome other than Passed or Failed
find "$results" -type f -name '*.trx' -print0 | xargs -0 -r cat \
    | tr '\r\n' '  ' | grep -o '<UnitTestResult [^>]*>' > "$work/results.txt" || true
: > "$work/skipped.txt"
while IFS= read -r element; do
    outcome=$(sed -n 's/.* outcome="\([^"]*\)".*/\1/p' <<<"$element")
    if [ "$outcome" != Passed ] && [ "$outcome" != Failed ]; then
        sed -n 's/.* testName="\([^"]*\)".*/\1/p' <<<"$element" >> "$work/skipped.txt"
    fi
done < "$work/results.txt"

if [ -s "$work/skipped.txt" ]; then
    count=$(wc -l < "$work/skipped.txt")
    names=$(paste -sd, "$work/skipped.txt" | sed 's/,/, /g')
    echo "Skipped tests ($count), so coverage is not final: $names"
    if [ -n "${CI:-}" ]; then failed=1; fi
fi

if [ -z "$minimum" ]; then
    finish
fi

# Covered lines, by path relative to the working directory
mapfile -d '' reports < <(find "$results" -type f -name coverage.cobertura.xml -print0)
if [ "${#reports[@]}" -eq 0 ]; then
    echo "No coverage report was produced."
    exit 1
fi

root=$(pwd)
: > "$work/hits.tsv"
for report in "${reports[@]}"; do
    # One tag per line, so awk can read the XML
    sed 's/></>\n</g' "$report" | awk -v root="$root" '
        function attr(s, name,    m) {
            if (!match(s, " " name "=\"[^\"]*\"")) return ""
            m = substr(s, RSTART + length(name) + 3, RLENGTH - length(name) - 4)
            return m
        }
        function exists(path,    r) { r = (getline x < path); close(path); return r >= 0 }
        { sub(/^[ \t\r]+/, ""); sub(/[ \t\r]+$/, "") }
        /^<source>/ { s = $0; sub(/^<source>/, "", s); sub(/<\/source>.*$/, "", s); sub(/\/+$/, "", s); sources[++nsources] = s; next }
        /^<class / {
            name = attr($0, "filename"); path = ""
            # Generated code is not ours to test, and may not exist on disk.
            if (name ~ /(^|\/)obj\//) next
            sources[nsources + 1] = root
            for (i = 1; i <= nsources + 1; i++) { if (exists(sources[i] "/" name)) { path = sources[i] "/" name; break } }
            if (path == "") { print "The coverage report names a file that does not exist: " name > "/dev/stderr"; exit 1 }
            if (index(path, root "/") == 1) path = substr(path, length(root) + 2)
            inMethod = 0; next
        }
        /^<method / { inMethod = 1; next }
        /^<\/method>/ { inMethod = 0; next }
        /^<\/class>/ { path = ""; next }
        /^<line / && path != "" && !inMethod {
            key = path "\t" attr($0, "number")
            h = attr($0, "hits") + 0
            if (!(key in hits) || h > hits[key]) hits[key] = h
            c = attr($0, "condition-coverage")
            if (c != "" && c !~ /^100%/) cond[key] = c
            next
        }
        END { for (key in hits) print key "\t" hits[key] "\t" ((key in cond) ? cond[key] : "") }
    ' >> "$work/hits.tsv" || exit 1
done

# Whole files and lines are keyed the same way in the diff, the new-file list and the coverage report.
# Gate on new and changed lines
awk -F'\t' -v work="$work" '
    FNR == 1 { part++ }
    part == 1 { hits[$1 "\t" $2] = $3; cond[$1 "\t" $2] = $4; measured[$1] = 1; next }
    part == 2 {
        if (substr($0, 1, 4) == "+++ ") {
            current = ""
            if (substr($0, 1, 6) == "+++ b/") { current = substr($0, 7); sub(/\t+$/, "", current) }
        } else if (current != "" && $0 ~ /^@@ -[^ ]+ \+[0-9]+(,[0-9]+)? @@/) {
            s = $0; sub(/^@@ -[^ ]+ \+/, "", s)
            first = s + 0; count = 1
            if (s ~ /^[0-9]+,/) { c = s; sub(/^[0-9]+,/, "", c); count = c + 0 }
            for (n = first; n < first + count; n++) changed[current "\t" n] = 1
            files[current] = 1
        }
        next
    }
    part == 3 { newFiles[$0] = 1; files[$0] = 1 }
    END {
        for (key in hits) { split(key, p, "\t"); if (p[1] in newFiles) changed[key] = 1 }
        for (f in files) if (!(f in measured)) print f > (work "/nodata.txt")
        relevant = 0; missed = 0
        for (key in changed) if (key in hits) {
            relevant++
            if (hits[key] == 0) { missed++; print key > (work "/missed.tsv") }
            else if (cond[key] != "") print key "\t" cond[key] > (work "/partial.tsv")
        }
        print relevant, missed
    }
' "$work/hits.tsv" "$results/changes.diff" "$results/new-files.txt" > "$work/stats.txt"

touch "$work/nodata.txt" "$work/missed.tsv" "$work/partial.tsv"
sort -u "$work/nodata.txt" | sed 's/^/No coverage data: /'

read -r relevant missed < "$work/stats.txt"
if [ "$relevant" -eq 0 ]; then
    echo "No new or changed lines to measure."
else
    sort -t$'\t' -k1,1 -k2,2n "$work/missed.tsv" | awk -F'\t' '
        $1 != file { if (file != "") print "Not covered: " file ": " lines; file = $1; lines = $2; next }
        { lines = lines ", " $2 }
        END { if (file != "") print "Not covered: " file ": " lines }'
    sort -t$'\t' -k1,1 -k2,2n "$work/partial.tsv" | awk -F'\t' '{ print "Partly covered branch: " $1 ": " $2 ": " $3 }'
    covered=$((relevant - missed))
    awk -v c="$covered" -v r="$relevant" -v m="$minimum" 'BEGIN { printf "Coverage of new and changed lines: %.1f%% (%d of %d), minimum %d%%\n", 100.0 * c / r, c, r, m }'
    if [ $((covered * 100)) -lt $((minimum * relevant)) ]; then failed=1; fi
fi

# Whole codebase, for information
if [ -s "$work/hits.tsv" ]; then
    total=$(awk -F'\t' '{ n++; if ($3 > 0) c++ } END { printf "Line coverage: %.1f%%", 100.0 * c / n }' "$work/hits.tsv")
    echo "$total" > "$results/summary.txt"
    echo "$total"
fi

finish
