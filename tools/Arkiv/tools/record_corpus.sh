#!/usr/bin/env bash
# record_corpus.sh NODE_RPC FROM TO OUT.jsonl — record the chain FROM..TO as engine_newPayloadV4 parameters, exported
# from a node that executed and validated it (debug_getRawBlock), so a benchmark replays exactly what the consensus
# client handed that node — no peers, no waiting for blocks. Needs the payloads example of src/native/arkiv-ffi
# (cargo build --release --example payloads there), or PAYLOADS_BIN naming a build of it elsewhere.
# Batches start at 50 blocks and halve when the node refuses one as too large (-32005, its batch response cap). A batch
# counts only when its response is exactly one JSON document, a single array holding exactly one member per block
# asked, each a JSON object with a one-line string result and no error; only that array's members go to the converter,
# in block order. A single block that still fails stops the run.
set -euo pipefail
rpc=$1; from=$2; to=$3; out=$4
checkout=$(realpath "$(dirname "$(realpath "$0")")/../../..")
if [ -n "${PAYLOADS_BIN:-}" ]; then
  case "$PAYLOADS_BIN" in
    /*) payloads=$PAYLOADS_BIN ;;
    *) payloads=$PWD/$PAYLOADS_BIN ;;
  esac
else
  payloads=$checkout/src/native/arkiv-ffi/target/release/examples/payloads
fi
# Checked before the download: the converter runs last, and the exit trap removes the blocks fetched.
[ -f "$payloads" ] && [ -x "$payloads" ] || { echo "no payloads converter (an executable file) at $payloads: build it (cargo build --release --example payloads in src/native/arkiv-ffi) or set PAYLOADS_BIN" >&2; exit 2; }
raw=$(mktemp); chunk=$(mktemp); trap 'rm -f "$raw" "$chunk"' EXIT
n=$from; size=50
while [ "$n" -le "$to" ]; do
  last=$(( n + size - 1 < to ? n + size - 1 : to ))
  python3 -I -c "import json,sys; a,b=int(sys.argv[1]),int(sys.argv[2]); print(json.dumps([{'jsonrpc':'2.0','id':i,'method':'debug_getRawBlock','params':[hex(i)]} for i in range(a,b+1)]))" "$n" "$last" \
    | curl -sf -m 120 -X POST -H 'content-type: application/json' --data-binary @- "$rpc" > "$chunk"
  # -s reads every JSON document in the response into one list: exactly one is allowed. The converter takes one raw
  # block, a string, per line: jq -r would print a string holding a line feed, or an object or array, as several lines.
  if jq -e -s --argjson first "$n" --argjson last "$last" '
    length == 1 and (.[0] |
      type == "array" and
      all(.[]; type == "object" and (.result | type == "string" and (contains("\n") | not)) and (has("error") | not)) and
      ([.[].id] | sort) == [range($first; $last + 1)])
  ' "$chunk" >/dev/null; then
    jq -s -r '.[0] | sort_by(.id)[] | .result' "$chunk" >> "$raw"
    n=$(( last + 1 )); [ $size -lt 50 ] && size=$(( size * 2 ))
  elif [ $size -gt 1 ]; then
    size=$(( size / 2 ))
  else
    echo "block $n: $(head -c 300 "$chunk")" >&2; exit 1
  fi
done
"$payloads" --rlp "$raw" > "$out"
echo "recorded $(wc -l < "$out") payloads ($from..$to) to $out"
