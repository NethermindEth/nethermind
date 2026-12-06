#!/usr/bin/env bash
set -euo pipefail
prompt_file=$1
tools=$2
shift 2
here=$(cd "$(dirname "$0")" && pwd)
prompt=$("$here/rule-bot" render "$prompt_file" "$@")
code=0
deny=()
if [ -n "${RUNNER_TEMP:-}" ]; then
  deny=(--disallowedTools "Edit(/$RUNNER_TEMP/**)" "Write(/$RUNNER_TEMP/**)")
fi
answer=$(claude -p "$prompt" --model "${RULE_BOT_MODEL:-opus}" --allowedTools "$tools" "${deny[@]}" --max-turns "${RULE_BOT_MAX_TURNS:-80}" --output-format json) || code=$?
jq -r '(.result // empty), "llm: \(.subtype // "?") after \(.num_turns // "?") turns"' <<< "$answer" 2> /dev/null || printf '%s\n' "$answer"
refused=$(jq -r '.permission_denials[]? | select(.tool_name == "Edit" or .tool_name == "Write") | "llm: refused \(.tool_name) \(.tool_input.file_path)"' <<< "$answer" 2> /dev/null || true)
if [ -n "$refused" ]; then
  printf '%s\n' "$refused"
  exit 3
fi
[ "$code" = 0 ] || exit "$code"
expect=${RULE_BOT_EXPECT_EDITS:-}
if [ -n "$expect" ] && git diff --quiet -- "$expect" && [ -z "$(git ls-files --others --exclude-standard -- "$expect")" ]; then
  echo "llm: no $expect file changed"
  exit 4
fi
