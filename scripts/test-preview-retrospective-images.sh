#!/usr/bin/env bash
set -euo pipefail

script="$(dirname "${BASH_SOURCE[0]}")/preview-retrospective-images.sh"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
export CURL_MARKER="$tmp/curl-called"

cat > "$tmp/curl" <<'STUB'
#!/bin/bash
touch "$CURL_MARKER"
exit 1
STUB
chmod +x "$tmp/curl"
export PATH="$tmp:$PATH"

run() {
  rm -f "$CURL_MARKER"
  status=0
  bash "$script" "$@" > "$tmp/log" 2>&1 || status=$?
}

expect_rejected() {
  run "$@"
  if [[ "$status" -ne 2 || -e "$CURL_MARKER" ]]; then
    printf 'Expected arguments to be rejected before fetching: %s\n' "$*" >&2
    cat "$tmp/log" >&2
    exit 1
  fi
  grep -q 'must be positive decimal integers' "$tmp/log"
}

expect_accepted() {
  run "$@"
  if [[ "$status" -ne 0 || ! -e "$CURL_MARKER" ]]; then
    printf 'Expected arguments to be accepted and fetched: %s\n' "$*" >&2
    cat "$tmp/log" >&2
    exit 1
  fi
}

expect_rejected 100 0
expect_rejected 100 -1
expect_rejected 100 abc
expect_rejected -1 10
expect_rejected 1000000000000000000 10
expect_accepted
expect_accepted 500 10
expect_accepted 999999999999999999 999999999999999999
echo 'Passed 5 invalid-input and 3 valid-input cases.'
