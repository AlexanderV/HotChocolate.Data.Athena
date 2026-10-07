#!/usr/bin/env bash
# Runs the test suite and prints a compact summary.
cd "$(dirname "$0")/.." || exit 1
dotnet test "$@" 2>&1 \
  | grep -E "error |warning |Passed!|Failed!|\[FAIL\]|Assert\.|Expected|Actual|Exception|↓|↑|Not found|In value|Sub-string" \
  | sed 's/\[D:.*//' | awk '!seen[$0]++' | head -${LINES_MAX:-60}
