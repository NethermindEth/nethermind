#!/usr/bin/env bash
# Map the upstream extra composer inputs to Nethermind flags.
set -euo pipefail
umask 077
: "${EEZ_L1_POSTER_KEY:?}" "${EEZ_DATA_DIR:?}"
set -a
# shellcheck source=/dev/null
. "${EEZ_DEPLOYMENTS_FILE:?}"
set +a
keystore="$EEZ_DATA_DIR/keystore"
password="$EEZ_DATA_DIR/password"
mkdir -p "$keystore"
[[ -f "$password" ]] || printf '%s\n' ci-only-public-devnet-key > "$password"
poster="$(printf '%s' "$EEZ_L1_POSTER_KEY" | /attester/nethermind-eez-attester keystore-import \
    --keystore-directory "$keystore" --password-file "$password" | tail -n 1)"
unset EEZ_L1_POSTER_KEY
provers="[\"${EEZ_PROVERS//,/\",\"}\"]"
exec /nethermind/entrypoint.sh \
    --Init.ChainSpecPath "${EEZ_L2_GENESIS:?}" --Init.BaseDbPath "$EEZ_DATA_DIR/db" \
    --Init.LogDirectory "$EEZ_DATA_DIR/logs" --KeyStore.KeyStoreDirectory "$keystore" \
    --Eez.Enabled true --Eez.SkipConsensusLayerCalls true --Eez.FollowerEnabled true \
    --Eez.L1RpcUrl "${EEZ_L1_RPC_URL:?}" --Eez.L1ChainId "${EEZ_L1_CHAIN_ID:?}" \
    --Eez.L1BeaconUrl "${EEZ_L1_BEACON_URL:?}" --Eez.L1ChainConfigPath "${EEZ_L1_CHAIN_CONFIG:?}" \
    --Eez.RegistryAddress "${EEZ_REGISTRY_ADDRESS:?}" --Eez.RegistryDeployBlock "${EEZ_REGISTRY_DEPLOY_BLOCK:?}" \
    --Eez.RollupId "${EEZ_ROLLUP_ID:?}" --Eez.L1PollingIntervalMs 500 \
    --Eez.L2BlockTimeSeconds "$(( ${EEZ_L2_BLOCK_TIME_MS:?} / 1000 ))" --Eez.L1LogScanBlocks 128 \
    --Eez.SequencerRpcUrl "${EEZ_L2_REFERENCE_RPC_URL:?}" --Eez.ComposerEnabled true \
    --Eez.WitnessRpcUrl "${EEZ_L2_WITNESS_RPC_URL:?}" --Eez.ComposerSettleBlocks 12 \
    --Eez.Provers "$provers" --Eez.PosterAddress "$poster" --Eez.PosterPasswordFile "$password" \
    --Eez.L1BuilderRpcUrl "${EEZ_L1_BUILDER_RPC_URL:?}" --Eez.PostBatchPriorityFee 1000000000 \
    --Eez.ProofTimeMs 2500 --Eez.SubmissionSlackMs 7500 \
    --Sync.FastSync false --Sync.SnapSync false --Init.DiscoveryEnabled false --Pruning.Mode None \
    --JsonRpc.Enabled true --JsonRpc.Host 127.0.0.1 --JsonRpc.Port "${EEZ_RPC_PORT:?}" \
    --JsonRpc.EnginePort "$(( EEZ_RPC_PORT + 1 ))" --Network.P2PPort "$(( EEZ_RPC_PORT + 2 ))" \
    --Metrics.Enabled false
