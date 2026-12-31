#!/usr/bin/env bash
# Builds and checks the web app (src/FreeHold.Web) in a Node container, so no Node is needed on this computer.
#
#   ./scripts/web.sh           type check, tests and build into src/FreeHold.Api/wwwroot/app
#   ./scripts/web.sh build     build only
#   ./scripts/web.sh test      type check and tests only
#   ./scripts/web.sh dev       serve the app on http://localhost:5191/app/, passing API calls to another server
#
# FREEHOLD_SERVER  that server's address, for dev (default: http://localhost:8080). Its sign-in provider must allow
#                  http://localhost:5191/app/ as a return address.
# WEB_PORT         the port for dev (default: 5191)
set -euo pipefail
cd "$(dirname "$0")/.."

case "${1:-}" in
    "") steps="npm run check && npm test && npm run build" ;;
    build) steps="npm run build" ;;
    test) steps="npm run check && npm test" ;;
    dev) steps="npm run dev" ;;
    *) echo "Usage: ./scripts/web.sh [build | test | dev]" >&2; exit 2 ;;
esac

network=()
if [ "${1:-}" = dev ]; then
    # The host's network, so that the browser reaches it on localhost and nothing else can.
    network=(--network host -e FREEHOLD_SERVER="${FREEHOLD_SERVER:-http://localhost:8080}" -e WEB_PORT="${WEB_PORT:-5191}")
fi

mkdir -p src/FreeHold.Api/wwwroot/app
exec docker run --rm --init --user "$(id -u):$(id -g)" \
    ${network[@]+"${network[@]}"} \
    -e HOME=/tmp -e CI="${CI:-}" -e WEB_OUT=/out \
    -v "$PWD/src/FreeHold.Web":/web \
    -v "$PWD/LICENSE":/LICENSE:ro \
    -v "$PWD/src/FreeHold.Api/wwwroot/app":/out \
    -w /web node:24-alpine sh -c "npm ci --no-audit --no-fund && $steps"
