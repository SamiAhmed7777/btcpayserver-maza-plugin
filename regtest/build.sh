#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
patch -d work/core -p1 <regtest/core.patch
docker run --rm -i -v "$PWD/work/core:/core" -w /core debian:bookworm bash <regtest/build-core.sh
