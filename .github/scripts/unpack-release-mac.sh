#!/bin/bash
set -euo pipefail

archive="terrabuild-${GITHUB_REF_NAME#v}-darwin-unsigned.zip"
test "$(shasum -a 256 "$archive" | cut -d' ' -f1)" = "$MAC_SHA256"
mkdir -p .out/darwin
unzip -q "$archive" -d .out/darwin
test -f .out/darwin/arm64/terrabuild
test ! -L .out/darwin/arm64/terrabuild
chmod +x .out/darwin/arm64/terrabuild
