#!/bin/bash
set -euo pipefail

# Cross-built single-file executables need a local signature on Apple silicon.
# Only this disposable verification copy is modified.
test "$(uname -m)" = arm64
xcrun --find notarytool
xcrun --find clang
binary=.out/darwin/arm64/terrabuild
test -f "$binary" && test ! -L "$binary" || exit 1
test "$(lipo -archs "$binary")" = arm64
chmod +x "$binary"
codesign --force --sign - "$binary"
test "$("$binary" version)" = "Terrabuild $GITHUB_REF_NAME+$GITHUB_SHA"
"$binary" run --help >/dev/null
