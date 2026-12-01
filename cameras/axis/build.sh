#!/bin/bash
# Builds the ACAP for aarch64 (ARTPEC-8/9) and copies the .eap to ./build.
set -euo pipefail
cd "$(dirname "$0")"
docker build --tag edgerec-axis:dev --build-arg ARCH=aarch64 .
rm -rf build
mkdir build
cid=$(docker create edgerec-axis:dev)
docker cp "$cid":/opt/app/. ./build/
docker rm "$cid" >/dev/null
ls -l build/*.eap
