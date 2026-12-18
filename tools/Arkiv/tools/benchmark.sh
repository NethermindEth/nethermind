#!/usr/bin/env bash
# benchmark.sh CLIENT PAYLOADS.jsonl OUT_DIR — import the same engine_newPayloadV4 stream into one execution client
# from an empty datadir, with no peers, and record throughput, latency, peak RSS and database size.
#
# CLIENT is "nethermind" (NETHERMIND = the Runner's output directory, built with the Arkiv native library)
# or "arkiv-reth" (ARKIV_RETH = the arkiv-reth binary, built from github.com/Arkiv-Network/arkiv at the tag the
# network runs). GENESIS is the network's genesis file. Each client runs as its network deploys it: arkiv-reth
# with its default (head-only) GolemDB history, Nethermind with the archive configuration.
#
# Runs must be sequential: two clients importing at once compete for cores, memory bandwidth and disk, unevenly.
# CLIENT_CPUS (e.g. 8-23) and FEEDER_CPUS (e.g. 6-7) pin the client and the feeder with taskset, so every run gets
# the same cores; anything else on the host belongs on other cores. Besides wall time the result records the
# client's CPU time (user + system) and the host's load average, so contention can be read off each run.
#
# OUT_DIR must be a directory or absent. It is created; an empty one, or one an earlier run of this script made (it
# keeps a .arkiv-benchmark marker), is replaced; any other nonempty OUT_DIR is refused unless BENCHMARK_REPLACE=1. The
# root is refused, and so is an OUT_DIR that holds any entry an input is reached through (the payloads, the Runner
# directory and its nethermind.dll, the arkiv-reth binary, the genesis file, these tools and their engine_feed.py):
# the input itself, a directory on its path, or a link on the way to it, followed link by link. That holds with or
# without BENCHMARK_REPLACE. ARKIV_RETH is taken as a path, never looked up on PATH (a bare name means the file in the
# current directory): it is made absolute once, checked, and that exact path is launched. The Runner needs a regular
# nethermind.dll, the arkiv-reth binary must be a regular executable file, the feeder a regular file, and the genesis
# and payloads files regular nonempty files. Nothing is removed before all of this checks out. The feeder stops at the
# first payload or forkchoice status that is not VALID.
set -euo pipefail
pin_client=(); [ -n "${CLIENT_CPUS:-}" ] && pin_client=(taskset -c "$CLIENT_CPUS")
pin_feeder=(); [ -n "${FEEDER_CPUS:-}" ] && pin_feeder=(taskset -c "$FEEDER_CPUS")
fail() { echo "benchmark.sh: $*" >&2; exit 2; }
[ $# -eq 3 ] || fail "usage: benchmark.sh nethermind|arkiv-reth PAYLOADS.jsonl OUT_DIR"
client=$1; payloads=$2; out=$(realpath -m "$3"); marker=.arkiv-benchmark
tools=$(dirname "$(realpath "$0")")
feeder=$tools/engine_feed.py
[ -f "$feeder" ] || fail "the feeder $feeder is missing (it must be a regular file beside this script)"
case "$client" in
  nethermind) [ -d "${NETHERMIND:-}" ] && [ -f "$NETHERMIND/nethermind.dll" ] || fail "NETHERMIND must be the Runner's output directory (no nethermind.dll in '${NETHERMIND:-}')"
              inputs=("$NETHERMIND" "$NETHERMIND/nethermind.dll") ;;
  arkiv-reth) [ -n "${ARKIV_RETH:-}" ] || fail "ARKIV_RETH must be the arkiv-reth binary, an executable file"
              # One absolute path, checked and launched as is: a bare name is never looked up on PATH.
              case "$ARKIV_RETH" in /*) reth_bin=$ARKIV_RETH ;; *) reth_bin=$PWD/$ARKIV_RETH ;; esac
              [ -f "$reth_bin" ] && [ -x "$reth_bin" ] || fail "ARKIV_RETH must be the arkiv-reth binary, an executable file ('$ARKIV_RETH')"
              [ -f "${GENESIS:-}" ] && [ -s "$GENESIS" ] || fail "GENESIS must be the network's genesis file, a nonempty file ('${GENESIS:-}')"
              inputs=("$reth_bin" "$GENESIS") ;;
  *) fail "unknown client $client (nethermind or arkiv-reth)" ;;
esac
[ -f "$payloads" ] && [ -s "$payloads" ] || fail "no payloads in $payloads"
[ "$out" != / ] || fail "refusing / as the output directory"
# Every entry an input is reached through, resolving its path one component and one link at a time as opening it does:
# none may lie in OUT_DIR, or replacing OUT_DIR would remove the input or a link the launch goes through.
why=$(python3 -I - "$out" "$payloads" "${inputs[@]}" "$tools" "$feeder" <<'PY' 2>&1
import os, sys
out, inputs = sys.argv[1], sys.argv[2:]

def walk(path, depth=0):
    """The entries opened while resolving `path` (each component, each link followed), and where it ends."""
    if depth > 40:
        sys.exit(f"too many links on the way to {path}")
    cur, seen = ("/" if path.startswith("/") else os.getcwd()), []
    for part in [p for p in path.split("/") if p not in ("", ".")]:
        if part == "..":
            cur = os.path.dirname(cur)
            continue
        entry = os.path.join(cur, part)
        seen.append(entry)
        if os.path.islink(entry):
            target = os.readlink(entry)
            more, cur = walk(target if target.startswith("/") else os.path.join(cur, target), depth + 1)
            seen += more
        else:
            cur = entry
    return seen, cur

for given in inputs:
    hit = next((e for e in walk(given)[0] if e == out or e.startswith(out + "/")), None)
    if hit:
        sys.exit(f"the input {given} is reached through {hit}, inside the output directory {out}")
PY
) || fail "$why"
[ ! -e "$out" ] || [ -d "$out" ] || fail "$out exists and is not a directory"
payloads=$(realpath "$payloads")
if [ -e "$out" ] && [ -n "$(ls -A "$out")" ] && [ ! -f "$out/$marker" ] && [ "${BENCHMARK_REPLACE:-}" != 1 ]; then
  fail "$out exists and is not this script's output: choose another directory, or set BENCHMARK_REPLACE=1 to replace it"
fi
rm -rf "$out"; mkdir -p "$out"; : > "$out/$marker"
head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n' > "$out/jwt.hex"
case "$client" in
  nethermind)
    engine=38551
    setsid "${pin_client[@]}" dotnet "$NETHERMIND/nethermind.dll" -c rabdi_archive -dd "$out/data" \
      --Network.StaticPeers "" --Network.MaxActivePeers 0 --Init.PeerManagerEnabled false \
      --JsonRpc.JwtSecretFile "$out/jwt.hex" --JsonRpc.Port 38545 --JsonRpc.EnginePort $engine \
      --Network.P2PPort 30414 --Network.DiscoveryPort 30414 > "$out/client.log" 2>&1 &
    ;;
  arkiv-reth)
    engine=48551
    ARKIV_STORE_PATH="$out/data/golemdb" setsid "${pin_client[@]}" "$reth_bin" node --chain "$GENESIS" --datadir "$out/data" \
      --authrpc.addr 127.0.0.1 --authrpc.port $engine --authrpc.jwtsecret "$out/jwt.hex" \
      --http --http.addr 127.0.0.1 --http.port 48545 --http.api eth,net,web3 --ipcdisable \
      --port 30415 --disable-discovery --max-outbound-peers 0 --max-inbound-peers 0 > "$out/client.log" 2>&1 &
    ;;
  *) echo "unknown client $client" >&2; exit 2 ;;
esac
pid=$!
trap 'kill $pid 2>/dev/null || true' EXIT
until curl -s -m 2 -o /dev/null -X POST "http://127.0.0.1:$engine"; do kill -0 $pid || { tail -20 "$out/client.log"; exit 1; }; sleep 1; done
sleep 5
( peak=0; while kill -0 $pid 2>/dev/null; do r=$(awk '/VmHWM/{print int($2/1024)}' /proc/$pid/status 2>/dev/null || echo 0); [ "${r:-0}" -gt $peak ] && peak=$r; echo $peak > "$out/peak_rss_mb"; sleep 5; done ) &
cat /proc/loadavg > "$out/loadavg_start"
( while kill -0 $pid 2>/dev/null; do cut -d' ' -f1 /proc/loadavg >> "$out/loadavg_samples"; sleep 30; done ) &
"${pin_feeder[@]}" python3 -I "$feeder" "http://127.0.0.1:$engine" "$out/jwt.hex" "$payloads" --fcu-every 1 --report "$out/feed.json" 2> "$out/feed.log"
sleep 3
tick=$(getconf CLK_TCK); read -r utime stime < <(awk '{print $14, $15}' /proc/$pid/stat)
cpu_s=$(( (utime + stime) / tick ))
kill $pid; wait $pid 2>/dev/null || true
load=$(awk '{s+=$1; n++} END {printf "%.1f", n ? s/n : 0}' "$out/loadavg_samples")
jq --arg client "$client" --argjson rss "$(cat "$out/peak_rss_mb")" --argjson db "$(du -sm "$out/data" | cut -f1)" \
  --argjson cpu "$cpu_s" --argjson load "$load" --arg cpus "${CLIENT_CPUS:-all}" \
  '. + {client: $client, peak_rss_mb: $rss, datadir_mb: $db, client_cpu_s: $cpu, cpu_ms_per_block: ((1000 * $cpu / .blocks) * 100 | round / 100), host_load_avg: $load, client_cpus: $cpus}' \
  "$out/feed.json" | tee "$out/result.json"
