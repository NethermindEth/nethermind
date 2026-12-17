#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
WORK="${FTB_WORK:-/tmp/ftb-replay}"
ROUNDS="${FTB_ROUNDS:-15}"
WARMUP="${FTB_WARMUP:-2}"
RPC_PORT="${FTB_RPC_PORT:-8545}"
ENGINE_PORT="${FTB_ENGINE_PORT:-8551}"
P2P_PORT="${FTB_P2P_PORT:-30303}"
NM="${ROOT}/src/Nethermind/artifacts/bin/Nethermind.Runner/release/nethermind.dll"

mkdir -p "${WORK}"
[ -f "${WORK}/jwt.hex" ] || head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n' > "${WORK}/jwt.hex"
[ -f "${NM}" ] || dotnet build "${ROOT}/src/Nethermind/Nethermind.Runner/Nethermind.Runner.csproj" -c Release -v q -nologo

python3 "${HERE}/replay.py" fetch --data "${WORK}/data"

CMD="dotnet ${NM} --config none --Init.ChainSpecPath ${WORK}/data/genesis.json --data-dir {datadir} \
 --Init.DiscoveryEnabled false --Init.PeerManagerEnabled false --Network.MaxActivePeers 0 \
 --Network.P2PPort ${P2P_PORT} --Network.DiscoveryPort ${P2P_PORT} \
 --JsonRpc.Enabled true --JsonRpc.Host 127.0.0.1 --JsonRpc.Port ${RPC_PORT} --JsonRpc.EnabledModules Eth,Net,Web3 \
 --JsonRpc.EngineHost 127.0.0.1 --JsonRpc.EnginePort ${ENGINE_PORT} --JsonRpc.JwtSecretFile ${WORK}/jwt.hex \
 --JsonRpc.MaxRequestBodySize 268435456 --Merge.Enabled true --Metrics.Enabled false \
 --Blocks.SlowBlockThresholdMs 0 --Blocks.TargetBlockGasLimit 60000000"
COMMON=(--data "${WORK}/data" --engine "http://127.0.0.1:${ENGINE_PORT}" --jwt "${WORK}/jwt.hex" --node-cmd "${CMD}")

python3 "${HERE}/replay.py" prepare "${COMMON[@]}" --pristine "${WORK}/pristine" --rpc "http://127.0.0.1:${RPC_PORT}"
python3 "${HERE}/replay.py" run "${COMMON[@]}" --pristine "${WORK}/pristine" --datadir "${WORK}/run" \
  --drop-cache --rounds "${ROUNDS}" --warmup "${WARMUP}" --client nethermind --label allcores --out "${WORK}/result-allcores.json"
python3 "${HERE}/replay.py" run "${COMMON[@]}" --pristine "${WORK}/pristine" --datadir "${WORK}/run" \
  --drop-cache --rounds "${ROUNDS}" --warmup "${WARMUP}" --client nethermind --label 1core --cpus 1 --out "${WORK}/result-1core.json"
python3 "${HERE}/replay.py" analyze "${WORK}/result-allcores.json" "${WORK}/result-1core.json"
