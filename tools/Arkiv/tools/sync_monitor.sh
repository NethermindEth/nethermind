#!/usr/bin/env bash
# sync_monitor.sh DATA_DIR [INTERVAL_SECONDS] [SAMPLES] — watch a node started by scripts/run-rabdi.sh on DATA_DIR:
# every INTERVAL seconds (30) append one sample to DATA_DIR/monitor.csv, until stopped or after SAMPLES samples. Its
# rows and the started.txt run-rabdi.sh writes are the input of tools/sync_report.py.
#
# Columns: utc (the sample's time, UTC, ISO 8601, as in started.txt); el_head (Nethermind's eth_blockNumber, decimal);
# cl_sync_distance, cl_is_syncing, cl_is_optimistic (Lighthouse's /eth/v1/node/syncing, as it answers them);
# el_peak_rss_mb (VmHWM of the process in el.pid); el_db_mb (DATA_DIR/el), golemdb_mb (the GolemDB store, its copies
# and the arkiv database under it), cl_db_mb (DATA_DIR/cl). Sizes and memory in MiB. A value the node did not give in
# that sample (an RPC down, a field missing) is left empty. Ports: EL_RPC (8545), CL_HTTP (5052), as for run-rabdi.sh.
# An omitted or empty INTERVAL uses 30 seconds; a supplied nonempty INTERVAL must be a decimal number of seconds:
# digits with an optional decimal point and fraction, or a point and a fraction (0.5, .5, 1.; 0: no pause). An omitted
# or empty SAMPLES uses 0 (until stopped); a supplied nonempty one must be a whole number. Anything else is refused
# before the first sample. A sample that cannot be appended, or a pause that fails, stops the monitor with exit 1.
set -uo pipefail
[ $# -ge 1 ] && [ $# -le 3 ] || { echo "usage: sync_monitor.sh DATA_DIR [INTERVAL_SECONDS] [SAMPLES]" >&2; exit 2; }
data=$(realpath "$1"); every=${2:-30}; samples=${3:-0}
[[ $every =~ ^([0-9]+[.]?[0-9]*|[.][0-9]+)$ ]] || { echo "sync_monitor.sh: the interval must be a number of seconds, not '$every'" >&2; exit 2; }
[[ $samples =~ ^[0-9]+$ ]] || { echo "sync_monitor.sh: the sample count must be a whole number, not '$samples'" >&2; exit 2; }
EL_RPC=${EL_RPC:-8545}; CL_HTTP=${CL_HTTP:-5052}
[ -d "$data/el" ] || { echo "sync_monitor.sh: $data/el does not exist: start the node with scripts/run-rabdi.sh $data first" >&2; exit 2; }
csv=$data/monitor.csv
columns=utc,el_head,cl_sync_distance,cl_is_syncing,cl_is_optimistic,el_peak_rss_mb,el_db_mb,golemdb_mb,cl_db_mb
[ -s "$csv" ] || echo "$columns" > "$csv" || { echo "sync_monitor.sh: cannot write $csv" >&2; exit 1; }
[ "$(head -1 "$csv")" = "$columns" ] || { echo "sync_monitor.sh: $csv has other columns than $columns" >&2; exit 2; }
mib() { [ $# -gt 0 ] && du -smc "$@" 2>/dev/null | tail -1 | cut -f1; }
n=0
while :; do
  utc=$(date -u +%Y-%m-%dT%H:%M:%SZ)
  head=$(curl -sf -m 5 -X POST -H 'content-type: application/json' --data '{"jsonrpc":"2.0","id":1,"method":"eth_blockNumber","params":[]}' \
    "http://127.0.0.1:$EL_RPC" | jq -r '.result // empty' 2>/dev/null)
  [[ $head =~ ^0x[0-9a-fA-F]+$ ]] && head=$((head)) || head=
  cl=$(curl -sf -m 5 "http://127.0.0.1:$CL_HTTP/eth/v1/node/syncing" | jq -r '.data | [("sync_distance", "is_syncing", "is_optimistic") as $k
    | if has($k) and .[$k] != null then .[$k] | tostring else "" end] | join(",")' 2>/dev/null)
  [ -n "$cl" ] || cl=,,
  pid=$(cat "$data/el.pid" 2>/dev/null)
  rss=$([ -n "$pid" ] && awk '/^VmHWM/ {print int($2 / 1024)}' "/proc/$pid/status" 2>/dev/null)
  mapfile -t golemdb < <(find "$data/el" -maxdepth 4 -type d \( -name 'arkiv_golemdb*' -o -name arkiv \) -prune 2>/dev/null)
  echo "$utc,$head,$cl,$rss,$(mib "$data/el"),$(mib "${golemdb[@]}"),$(mib "$data/cl")" >> "$csv" \
    || { echo "sync_monitor.sh: cannot append a sample to $csv" >&2; exit 1; }
  n=$((n + 1)); [ "$samples" -gt 0 ] && [ "$n" -ge "$samples" ] && exit 0
  sleep "$every" || { echo "sync_monitor.sh: sleep $every failed" >&2; exit 1; }
done
