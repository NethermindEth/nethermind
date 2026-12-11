#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0

tool="$1"
ready="$2"
output="$3"
expb_pid="$4"
ready_wait="${5:-150}"
[[ "$ready_wait" =~ ^[1-9][0-9]{0,2}$ ]] && (( ready_wait <= 600 )) || { echo 'Invalid native-ready wait (1..600 seconds)'; exit 1; }
child=""
mkdir -p "$output"
stop_owned_probe() {
  if [[ -n "$child" ]] && kill -0 "$child" 2>/dev/null; then
    kill -TERM "$child" 2>/dev/null || true
    wait "$child" 2>/dev/null || true
  fi
  exit 143
}
trap stop_owned_probe TERM INT
run_tool() {
  local marker="$1" destination="$2" limit="$3" mode="$4" result=0
  if [[ "$mode" == native ]]; then
    timeout --signal=TERM --kill-after=5s "${limit}s" "$tool" "$marker" "$destination" --native-only &
  else
    timeout --signal=TERM --kill-after=5s "${limit}s" "$tool" "$marker" "$destination" &
  fi
  child=$!
  wait "$child" || result=$?
  child=""
  return "$result"
}
for ((attempt=0; attempt<ready_wait; attempt++)); do
  [[ -s "$ready" ]] && break
  kill -0 "$expb_pid" 2>/dev/null || { echo 'Owned expb exited before native-ready marker'; exit 1; }
  sleep 1
done
test -s "$ready"
python3 - "$ready" "$output" <<'PY'
import json, sys
from pathlib import Path
value = json.loads(Path(sys.argv[1]).read_text())
output = Path(sys.argv[2])
for name, key, replacement in [('image', 'imageID', 'sha256:' + 'f' * 64),
                               ('start', 'processStartTicks', str(int(value['processStartTicks']) + 1))]:
    changed = dict(value)
    changed[key] = replacement
    (output / ('refuse-' + name + '.json')).write_text(json.dumps(changed))
PY
for mismatch in image start forced-gc; do
  marker="$output/refuse-$mismatch.json"; mode=native
  if [[ "$mismatch" == forced-gc ]]; then marker="$ready"; mode=heap; fi
  result=0
  run_tool "$marker" "$output/refuse-$mismatch" 15 "$mode" > "$output/refuse-$mismatch.log" 2>&1 || result=$?
  (( result != 0 && result != 124 && result != 137 ))
  case "$mismatch" in
    image) expected='Refusing mismatched, stale or stopped owned container';;
    start) expected='Native target process start ticks changed';;
    forced-gc) expected='Actual containers permit only native-only capture, never induced GC';;
  esac
  grep -F "$expected" "$output/refuse-$mismatch.log" > /dev/null
  test ! -e "$output/refuse-$mismatch/NATIVE-CAPTURE-COMPLETE.json"
  test ! -e "$output/refuse-$mismatch/FORCED-GC-WINDOW-START.json"
  echo "Owned native probe $mismatch refusal passed"
done
run_tool "$ready" "$output/capture" 90 native > "$output/native-capture.log" 2>&1
test -s "$output/capture/NATIVE-CAPTURE-COMPLETE.json"
python3 - "$output/capture/NATIVE-CAPTURE-COMPLETE.json" <<'PY'
import json, sys
from pathlib import Path
value = json.loads(Path(sys.argv[1]).read_text())
assert value['runtimeGcRangesRead'] and value['nativeOnly'] and value['containerID']
assert value['mappingRss'] > 0
PY
echo 'Owned non-suspending native map capture completed; no induced GC'
