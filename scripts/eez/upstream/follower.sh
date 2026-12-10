#!/usr/bin/env sh
# Map the upstream extra follower inputs to Nethermind flags.
set -eu
set -a
# shellcheck source=/dev/null
. "${EEZ_DEPLOYMENTS_FILE:?}"
set +a
set --
if [ "${EEZ_PROFILE:?}" = rollupx ]; then
    set -- --Eez.L1BeaconUrl "${EEZ_L1_BEACON_URL:?}" --Eez.L1ChainConfigPath "${EEZ_L1_CHAIN_CONFIG:?}"
fi
if [ "${EEZ_FOLLOW_REFERENCE:-false}" = true ] && [ -n "${EEZ_L2_REFERENCE_RPC_URL:-}" ]; then
    set -- "$@" --Eez.SequencerRpcUrl "$EEZ_L2_REFERENCE_RPC_URL"
fi
exec /nethermind/entrypoint.sh \
    --Init.ChainSpecPath "${EEZ_L2_GENESIS:?}" \
    --Init.BaseDbPath /data \
    --Init.LogDirectory /logs \
    --Eez.Enabled true \
    --Eez.SkipConsensusLayerCalls true \
    --Eez.FollowerEnabled true \
    --Eez.L1RpcUrl "${EEZ_L1_RPC_URL:?}" \
    --Eez.L1ChainId "${EEZ_L1_CHAIN_ID:?}" \
    --Eez.RegistryAddress "${EEZ_REGISTRY_ADDRESS:?}" \
    --Eez.RegistryDeployBlock "${EEZ_REGISTRY_DEPLOY_BLOCK:?}" \
    --Eez.RollupId "${EEZ_ROLLUP_ID:?}" \
    --Eez.L1PollingIntervalMs 500 \
    --Eez.L2BlockTimeSeconds "$(( ${EEZ_L2_BLOCK_TIME_MS:?} / 1000 ))" \
    --Eez.L1LogScanBlocks 128 \
    --Sync.FastSync false \
    --Sync.SnapSync false \
    --Init.DiscoveryEnabled false \
    --Pruning.Mode None \
    --Receipt.TxLookupLimit 0 \
    --JsonRpc.Enabled true \
    --JsonRpc.Host "${EEZ_RPC_HOST:-127.0.0.1}" \
    --JsonRpc.Port "${EEZ_RPC_PORT:?}" \
    --JsonRpc.EnginePort "$(( EEZ_RPC_PORT + 1 ))" \
    --Network.P2PPort "$(( EEZ_RPC_PORT + 2 ))" \
    --Network.DiscoveryPort "$(( EEZ_RPC_PORT + 2 ))" \
    --JsonRpc.EnabledModules Eth,Net,Web3,Debug,Trace "$@"
