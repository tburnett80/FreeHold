#!/usr/bin/env bash
# Turns one user's encrypted files back into ordinary ones, from the server's storage folder and the user's private
# key alone. The database is not needed. Needs "age" (https://age-encryption.org) and "jq".
#
#   scripts/rebuild-encrypted.sh KEY_FILE STORAGE_FOLDER USER_NUMBER OUTPUT_FOLDER
#
# KEY_FILE        holds the private key, the line that starts "AGE-SECRET-KEY-1"
# STORAGE_FOLDER  the server's Storage:RootPath, such as run/data, or a copy of it
# USER_NUMBER     the user's folder under STORAGE_FOLDER/library
# OUTPUT_FOLDER   where to write; it must be empty or not there yet
#
# It reads only; nothing in STORAGE_FOLDER changes. It cannot tell files, contacts and events in "Recently deleted"
# from live ones, so both come out. Run it on a computer you trust: what it writes is not encrypted.
set -euo pipefail
umask 077

if [ $# -ne 4 ]; then
    echo "Usage: $0 KEY_FILE STORAGE_FOLDER USER_NUMBER OUTPUT_FOLDER" >&2
    exit 2
fi

key=$1 storage=$2 user=$3 out=$4
for tool in age jq sha256sum; do
    command -v "$tool" >/dev/null || { echo "$tool is not installed." >&2; exit 2; }
done
[ -r "$key" ] || { echo "Cannot read the key file." >&2; exit 2; }
[[ $user =~ ^[0-9]+$ ]] || { echo "USER_NUMBER is a number." >&2; exit 2; }
[ -d "$storage/library/$user" ] || [ -d "$storage/records/$user" ] || { echo "Nothing is stored for that user." >&2; exit 2; }
if [ -d "$out" ] && [ -n "$(ls -A "$out")" ]; then
    echo "The output folder is not empty." >&2
    exit 2
fi
mkdir -p "$out"

# A part of a path that cannot lead out of the output folder.
safe_part() {
    local part=${1//[[:cntrl:]]/_}
    part=${part//\//_}
    case $part in "" | . | ..) part=_ ;; esac
    printf '%s' "${part:0:200}"
}

# The path, with a number added when something is there already.
free_path() {
    local folder=$1 name=$2 stem extension="" n=1 path
    stem=$name
    if [[ $name == ?*.* ]]; then
        stem=${name%.*} extension=.${name##*.}
    fi
    path=$folder/$name
    while [ -e "$path" ]; do
        n=$((n + 1))
        path="$folder/$stem ($n)$extension"
    done
    printf '%s' "$path"
}

files=0 records=0 failed=0
partial=$out/.partial
trap 'rm -f -- "$partial"' EXIT

while IFS= read -r -d '' info; do
    content=${info%.info.age}.age
    if ! details=$(age --decrypt --identity "$key" "$info" 2>/dev/null); then
        echo "Not opened with this key: ${info#"$storage"/}" >&2
        failed=$((failed + 1))
        continue
    fi

    name=$(jq -r '.name // "file"' <<<"$details")
    folder=$(jq -r '.folder // (if .takenAt then .takenAt[0:4] + "/" + .takenAt[5:7] else "Undated" end)' <<<"$details")
    expected=$(jq -r '.sha256 // ""' <<<"$details")
    if [ "$(jq -r '.editOf // ""' <<<"$details")" != "" ]; then
        if [[ $name == ?*.* ]]; then name="${name%.*} (edited).${name##*.}"; else name="$name (edited)"; fi
    fi

    # "/" is the top of the library.
    if [ "$folder" = / ]; then folder=; fi

    target=$out/files
    IFS=/ read -r -a parts <<<"$folder"
    for part in "${parts[@]}"; do
        target=$target/$(safe_part "$part")
    done

    if ! age --decrypt --identity "$key" --output "$partial" "$content" 2>/dev/null; then
        echo "Damaged or missing: ${content#"$storage"/}" >&2
        failed=$((failed + 1))
        rm -f -- "$partial"
        continue
    fi

    if [ -n "$expected" ] && [ "$(sha256sum <"$partial" | cut -d' ' -f1)" != "$expected" ]; then
        echo "Not what was uploaded (wrong checksum): ${content#"$storage"/}" >&2
        failed=$((failed + 1))
    fi

    mkdir -p -- "$target"
    mv -- "$partial" "$(free_path "$target" "$(safe_part "$name")")"
    files=$((files + 1))
done < <(if [ -d "$storage/library/$user" ]; then find "$storage/library/$user" -type f -name '*.info.age' -print0; fi)

for kind in contacts events; do
    [ -d "$storage/records/$user/$kind" ] || continue
    mkdir -p -- "$out/$kind"
    while IFS= read -r -d '' content; do
        name=$(basename "$content" .age)
        if age --decrypt --identity "$key" --output "$partial" "$content" 2>/dev/null; then
            mv -- "$partial" "$out/$kind/$(safe_part "$name").json"
            records=$((records + 1))
        else
            echo "Not opened with this key: ${content#"$storage"/}" >&2
            failed=$((failed + 1))
            rm -f -- "$partial"
        fi
    done < <(find "$storage/records/$user/$kind" -type f -name '*.age' -print0)
done

echo "Wrote $files files and $records contacts and events to $out. Problems: $failed."
echo "Some of these may be items that were in Recently deleted."
[ "$failed" -eq 0 ]
