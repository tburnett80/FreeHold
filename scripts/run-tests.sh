#!/usr/bin/env bash
# Runs inside the container that test.sh starts. Do not run it directly.
set -euo pipefail
mode=$1

export GIT_OPTIONAL_LOCKS=0 GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=safe.directory GIT_CONFIG_VALUE_0=/repo

# Start with empty results, and leave them owned by whoever owns the repository.
find /results -mindepth 1 -delete
trap 'chown -R --reference=/repo /results' EXIT

# Copy tracked and new files, but nothing git ignores.
mkdir /work
cd /repo
git ls-files -z --cached --others --exclude-standard \
    | while IFS= read -r -d '' file; do if [ -f "$file" ]; then printf '%s\0' "$file"; fi; done \
    | tar --create --null --files-from=- \
    | tar --extract --directory=/work

# On 64-bit ARM, "dotnet test" fails after every test has passed: its check of the permissions on its own temporary
# folder is broken there (https://github.com/microsoft/vstest/issues/16657). Skipping the check does not hide test
# failures. Remove this once the .NET 10 SDK image has the fix.
if [ "$(uname -m)" = aarch64 ]; then
    export VSTEST_DISABLE_ARTIFACTS_DIRECTORY_VERIFICATION=1
fi

cd /work/src
dotnet build -c Release

if [ "$mode" = unit ]; then
    dotnet test --no-build -c Release --results-directory /results --logger trx --filter "TestCategory=Unit"
    cd /work
    scripts/check-test-run.sh /results
    exit
fi

dotnet test --no-build -c Release --results-directory /results \
    --logger trx --collect "XPlat Code Coverage"

# Find what changed since this branch left the base branch, including uncommitted work.
cd /repo
base=${COVERAGE_BASE:-main}
if ! git rev-parse --verify --quiet "$base^{commit}" >/dev/null; then base=origin/$base; fi
if ! start=$(git merge-base HEAD "$base"); then
    echo "Cannot compare with '$base'. Fetch it with its history, or set COVERAGE_BASE." >&2
    exit 1
fi
git diff --unified=0 --no-renames --no-color --no-ext-diff "$start" -- 'src/*.cs' > /results/changes.diff
git ls-files --others --exclude-standard -- 'src/*.cs' > /results/new-files.txt

cd /work
scripts/check-test-run.sh /results 80
