#!/usr/bin/env bash
# run-rabdi.sh DATA_DIR — a Rabdi node: Nethermind (with the Arkiv plugin) and a Lighthouse beacon node.
#
# The native counterpart of db-chain-networks' networks/testnet/rabdi/run-node.sh, with Nethermind as the
# execution client: same peers (p2p.yaml), same consensus flags, and the watchers registered as trusted beacon
# peers at every start. It is an archive node that syncs from genesis: every block is executed.
#
# With STATE_PEER and CHECKPOINT_URL it is a node of the `rabdi` preset that joins by state sync instead. STATE_PEER is
# the enode of a Nethermind node that serves its state, CHECKPOINT_URL the beacon API Lighthouse takes its first block
# from. Set both at every start.
#
# Environment: NETWORK_DIR (a db-chain-networks networks/testnet/rabdi checkout), NETHERMIND (the Runner's output
# directory), LIGHTHOUSE (the lighthouse binary). Ports: EL_RPC (8545), EL_ENGINE (8551), EL_P2P (30303),
# CL_HTTP (5052), CL_P2P (9000). EL_EXTRA_ARGS is appended to Nethermind's arguments (e.g. health-check thresholds on
# a large shared volume, whose free percentage says little about the space this node needs).
set -euo pipefail
data=$(realpath -m "$1"); mkdir -p "$data"/{el,cl}
: "${NETWORK_DIR:?}" "${NETHERMIND:?}" "${LIGHTHOUSE:?}"
EL_RPC=${EL_RPC:-8545}; EL_ENGINE=${EL_ENGINE:-8551}; EL_P2P=${EL_P2P:-30303}; CL_HTTP=${CL_HTTP:-5052}; CL_P2P=${CL_P2P:-9000}

[ -s "$data/jwt.hex" ] || { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n' > "$data/jwt.hex"; chmod 600 "$data/jwt.hex"; }
el_peers=$(grep -oE 'enode://[^ ]+' "$NETWORK_DIR/p2p.yaml" | paste -sd, -)
cl_enrs=$(grep -oE 'enr:[A-Za-z0-9_-]+' "$NETWORK_DIR/p2p.yaml" | paste -sd, -)

el_args=(-c rabdi_archive); cl_args=(--allow-insecure-genesis-sync)
if [ -n "${STATE_PEER:-}${CHECKPOINT_URL:-}" ]; then
  el_args=(-c rabdi --Arkiv.StateSync true); cl_args=(--checkpoint-sync-url "${CHECKPOINT_URL:?}")
  el_peers="${STATE_PEER:?},$el_peers"
elif [ -d "$data/el/nethermind_db/rabdi" ]; then
  echo "$data holds a node that joined by state sync: set STATE_PEER and CHECKPOINT_URL" >&2; exit 1
fi

setsid dotnet "$NETHERMIND/nethermind.dll" \
  "${el_args[@]}" -dd "$data/el" \
  --Network.StaticPeers "$el_peers" \
  --JsonRpc.JwtSecretFile "$data/jwt.hex" --JsonRpc.Port "$EL_RPC" --JsonRpc.EnginePort "$EL_ENGINE" \
  --Network.P2PPort "$EL_P2P" --Network.DiscoveryPort "$EL_P2P" ${EL_EXTRA_ARGS:-} \
  > "$data/el.log" 2>&1 &
echo $! > "$data/el.pid"

# The watchers as trusted beacon peers (run-node.sh's register()). This starts before Lighthouse, whose beacon API
# refuses connections until it is up, so a watcher the API has not taken is posted again every REGISTER_DELAY
# seconds (5), up to REGISTER_ATTEMPTS times (120); one it took is not posted again. The outcome goes to cl.log.
REGISTER_ATTEMPTS=${REGISTER_ATTEMPTS:-120}; REGISTER_DELAY=${REGISTER_DELAY:-5}
register_watchers() {
  local pending=(${cl_enrs//,/ }) left enr attempt
  local total=${#pending[@]}
  for (( attempt = 1; ; attempt++ )); do
    left=()
    for enr in "${pending[@]}"; do
      curl -sf -m 5 -X POST -H 'content-type: application/json' --data "{\"enr\":\"$enr\"}" "http://127.0.0.1:$CL_HTTP/lighthouse/add_peer" >/dev/null || left+=("$enr")
    done
    pending=("${left[@]}")
    [ ${#pending[@]} -eq 0 ] && { echo "registered the $total watchers as trusted beacon peers"; return 0; }
    [ "$attempt" -lt "$REGISTER_ATTEMPTS" ] || {
      echo "gave up registering ${#pending[@]} of the $total watchers as trusted beacon peers after $attempt attempts: ${pending[*]}"; return 1; }
    sleep "$REGISTER_DELAY"
  done
}
( register_watchers >> "$data/cl.log" 2>&1 ) &

setsid "$LIGHTHOUSE" beacon_node --testnet-dir "$NETWORK_DIR" --datadir "$data/cl" \
  --execution-endpoint "http://127.0.0.1:$EL_ENGINE" --execution-jwt "$data/jwt.hex" \
  --http --http-address 127.0.0.1 --http-port "$CL_HTTP" --port "$CL_P2P" --quic-port $((CL_P2P + 1)) \
  --boot-nodes "$cl_enrs" --disable-discovery \
  "${cl_args[@]}" --ignore-ws-check --disable-optimistic-finalized-sync \
  >> "$data/cl.log" 2>&1 &
echo $! > "$data/cl.pid"
echo "EL pid $(cat "$data/el.pid"), CL pid $(cat "$data/cl.pid"); logs in $data/{el,cl}.log"
