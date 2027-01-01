#!/usr/bin/env bash
# Runs the tests in a .NET SDK container, the same way for developers and CI. See docs/TESTING.md.
#
#   ./scripts/test.sh          all tests, coverage and the coverage gate, using PostgreSQL
#   ./scripts/test.sh --sqlite      all tests, using SQLite instead of PostgreSQL, as CI runs them
#   ./scripts/test.sh --unit   unit tests only, without the coverage gate
#   ./scripts/test.sh --sqlserver   all tests, using SQL Server instead of PostgreSQL
#
# Start the services that integration tests need first. Without them, those tests are skipped:
#   docker compose -f compose.test.yaml up -d --wait
#   docker compose -f compose.test.yaml --profile sqlserver up -d --wait   (for --sqlserver)
#
# Reports are written to test-artifacts/.
#
# COVERAGE_BASE  branch or commit that changes are compared with (default: main)
# CI             when set, a skipped test fails the run
set -euo pipefail
cd "$(dirname "$0")/.."

provider=PostgreSql
connection="Host=postgres;Database=freehold;Username=freehold_server;Password=local-test-only"
case "${1:-}" in
    "") mode=all ;;
    --unit) mode=unit ;;
    --sqlite)
        mode=all
        provider=Sqlite
        connection="Data Source=/tmp/freehold-test.db"
        ;;
    --sqlserver)
        mode=all
        provider=SqlServer
        connection="Server=sqlserver;Database=freehold;User Id=freehold_server;Password=Local-test-only-1;TrustServerCertificate=True"
        ;;
    *) echo "Usage: ./scripts/test.sh [--unit | --sqlite | --sqlserver]" >&2; exit 2 ;;
esac

# The repository is mounted read-only and copied, so a run only writes to test-artifacts.
mkdir -p test-artifacts

# Join the network of compose.test.yaml when it is running.
services=()
network=
admin=
[ "$provider" != PostgreSql ] \
    || admin="Host=postgres;Database=postgres;Username=postgres;Password=local-test-only"
if [ "$mode" != unit ] && docker network inspect freehold-test >/dev/null 2>&1; then
    network=yes
    services=(--network freehold-test -e FREEHOLD_TEST_KEYCLOAK=http://keycloak:8080)
fi

# SQLite is a file that the tests create, so it needs no service.
if [ "$mode" = all ] && { [ -n "$network" ] || [ "$provider" = Sqlite ]; }; then
    services+=(-e "FREEHOLD_TEST_DATABASE_PROVIDER=$provider" -e "FREEHOLD_TEST_DATABASE=$connection")
    # For the tests of updates, which make databases and accounts of their own.
    services+=(-e "FREEHOLD_TEST_DATABASE_ADMIN=$admin")
fi

# The small tmpfs is for tests that fill a disk.
exec docker run --rm --init \
    ${services[@]+"${services[@]}"} \
    --tmpfs /small-disk:size=1m \
    -e FREEHOLD_TEST_SMALL_DISK=/small-disk \
    -v "$PWD":/repo:ro \
    -v "$PWD/test-artifacts":/results \
    -v freehold-nuget:/root/.nuget/packages \
    -e CI="${CI:-}" \
    -e COVERAGE_BASE="${COVERAGE_BASE:-}" \
    -e DOTNET_NOLOGO=1 \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    -e ASPIRE_CLI_TELEMETRY_OPTOUT=true \
    mcr.microsoft.com/dotnet/sdk:10.0 bash /repo/scripts/run-tests.sh "$mode"
