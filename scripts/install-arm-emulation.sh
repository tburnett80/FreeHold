#!/usr/bin/env bash
# Installs QEMU arm64 emulation for Docker so arm64 images build and run on an x64 machine.
# Not needed on a Pi or an ARM cloud machine, and not needed until ARM must be tested from x64.
#
#   ./scripts/install-arm-emulation.sh
#
# This is a system-wide change: it registers binfmt handlers in the host kernel through a
# privileged container, and they last until reboot. Afterwards, to check arm64 here:
#   docker build --platform linux/arm64 -t freehold:arm64 .
#   DOCKER_DEFAULT_PLATFORM=linux/arm64 ./scripts/test.sh   (slow)
set -euo pipefail

if [ "$(uname -m)" != x86_64 ]; then
    echo "This machine is $(uname -m), not x86_64; arm64 runs natively. Nothing to do." >&2
    exit 0
fi
command -v docker >/dev/null || { echo "docker is not installed." >&2; exit 1; }

echo "Installing arm64 emulation (privileged container, tonistiigi/binfmt)..."
docker run --privileged --rm tonistiigi/binfmt --install arm64

echo "Checking that arm64 containers run..."
docker run --rm --platform linux/arm64 mcr.microsoft.com/dotnet/runtime-deps:10.0 uname -m | grep -qx aarch64
echo "arm64 emulation works."
