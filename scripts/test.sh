#!/usr/bin/env bash
# Runs the tests in a .NET SDK container, the same way for developers and CI. See docs/TESTING.md.
#
#   ./scripts/test.sh          all tests, coverage and the coverage gate
#   ./scripts/test.sh --unit   unit tests only, without the coverage gate
#
# Reports are written to test-artifacts/.
#
# COVERAGE_BASE  branch or commit that changes are compared with (default: main)
# CI             when set, a skipped test fails the run
set -euo pipefail
cd "$(dirname "$0")/.."

case "${1:-}" in
    "") mode=all ;;
    --unit) mode=unit ;;
    *) echo "Usage: ./scripts/test.sh [--unit]" >&2; exit 2 ;;
esac

# The repository is mounted read-only and copied, so a run only writes to test-artifacts.
mkdir -p test-artifacts
exec docker run --rm --init \
    -v "$PWD":/repo:ro \
    -v "$PWD/test-artifacts":/results \
    -v freehold-nuget:/root/.nuget/packages \
    -e CI="${CI:-}" \
    -e COVERAGE_BASE="${COVERAGE_BASE:-}" \
    -e DOTNET_NOLOGO=1 \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    -e ASPIRE_CLI_TELEMETRY_OPTOUT=true \
    mcr.microsoft.com/dotnet/sdk:10.0 bash /repo/scripts/run-tests.sh "$mode"
