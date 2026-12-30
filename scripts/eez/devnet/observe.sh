#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
: "${KURTOSIS_ENCLAVE:?}"
: "${EEZ_CI_RESULT_DIR:?}"
: "${EEZ_UPSTREAM:?}"
phase="${1:?}"
# shellcheck source=/dev/null
source "$EEZ_UPSTREAM/testing/kurtosis/ports.sh" >/dev/null
deployment="$EEZ_CI_RESULT_DIR/deployment"
connection="$EEZ_CI_RESULT_DIR/connection"
if [[ ! -f "$deployment/deployments.env" ]]; then
    mkdir -p "$deployment" "$connection"
    kurtosis files download "$KURTOSIS_ENCLAVE" eez-deployments "$deployment" >/dev/null
    kurtosis files download "$KURTOSIS_ENCLAVE" nethermind-connection "$connection" >/dev/null
fi
set -a
# shellcheck source=/dev/null
source "$deployment/deployments.env"
set +a
http_url() {
    if [[ "$1" == http://* || "$1" == https://* ]]; then printf '%s' "$1"; else printf 'http://%s' "$1"; fi
}
verify() {
    local service="$1" name="$2" minimum="$3" height="$4"
    local url ready=0
    url="$(kurtosis port print "$KURTOSIS_ENCLAVE" "$service" rpc)"
    url="$(http_url "$url")"
    for ((attempt=0; attempt<60; attempt++)); do
        if cast block 0 --rpc-url "$url" >/dev/null 2>&1; then ready=1; break; fi
        sleep 2
    done
    (( ready == 1 )) || { echo "Nethermind genesis RPC did not become ready" >&2; return 1; }
    local genesis_args=() observation_phase="$name"
    if [[ "$name" == initial-genesis ]]; then
        genesis_args=(--genesis-only)
        observation_phase=verify-eezl2-deployment
    elif [[ "$name" == verify-eezl2-deployment && -s "$EEZ_CI_RESULT_DIR/initial-genesis.json" ]]; then
        genesis_args=(--genesis-evidence "$EEZ_CI_RESULT_DIR/initial-genesis.json")
    elif [[ "$name" != verify-eezl2-deployment ]]; then
        genesis_args=(--genesis-evidence "$EEZ_CI_RESULT_DIR/verify-eezl2-deployment.json")
    fi
    python3 "$HERE/verify.py" \
        --l1 "$EEZ_DEVNET_L1_RPC" --reference "$EEZ_DEVNET_L2_RPC" --candidate "$url" \
        --registry "$EEZ_REGISTRY_ADDRESS" --registry-call "$(cast calldata 'rollups(uint64)' "$EEZ_ROLLUP_ID")" \
        --genesis "$EEZ_INITIAL_BLOCK_HASH" --l1-chain-id "$(cat "$connection/l1-chain-id")" \
        --l2-chain-id "$(cast chain-id --rpc-url "$EEZ_DEVNET_L2_RPC")" \
        --profile "$EEZ_PROFILE" --phase "$observation_phase" --minimum-native "$minimum" --minimum-height "$height" \
        --output "$EEZ_CI_RESULT_DIR/$name.json" "${genesis_args[@]}"
}
wait_for_log() {
    local service="$1" pattern="$2" deadline=$((SECONDS + 180)) logs
    while :; do
        logs="$(timeout 10s kurtosis service logs --all "$KURTOSIS_ENCLAVE" "$service" 2>/dev/null | sed 's/\x1b\[[0-9;]*m//g' || true)"
        if grep -qE "$pattern" <<< "$logs"; then return 0; fi
        (( SECONDS < deadline )) || { echo "relay readiness missing for $service" >&2; return 1; }
        sleep 5
    done
}
if [[ "$phase" == genesis ]]; then
    verify nethermind-l2 initial-genesis 0 1
    if [[ "${EEZ_PROFILE:?}" == rollup0 ]]; then
        : "${KURTOSIS_BUILDER_SERVICE:?}"
        wait_for_log mev-relay-api 'validator registrations call processed.*numRegistrations(New)?=[1-9][0-9]*'
        kurtosis service stop "$KURTOSIS_ENCLAVE" mev-relay-housekeeper
        kurtosis service start "$KURTOSIS_ENCLAVE" mev-relay-housekeeper
        wait_for_log "$KURTOSIS_BUILDER_SERVICE" 'Updated validator registrations.*len=[1-9][0-9]*'
    fi
elif [[ "$phase" == recovery ]]; then
    verify nethermind-l2 before-restart 1 1
    height="$(jq -r '.height' "$EEZ_CI_RESULT_DIR/before-restart.json")"
    kurtosis service stop "$KURTOSIS_ENCLAVE" nethermind-l2
    kurtosis service start "$KURTOSIS_ENCLAVE" nethermind-l2
    verify nethermind-l2 after-restart 1 "$height"
    height="$(jq -r '.height' "$EEZ_CI_RESULT_DIR/after-restart.json")"
    python3 "$HERE/prepare.py" late --output "$EEZ_CI_RESULT_DIR/late-package" \
        --connection "$connection" --follower-image "$EEZ_NETHERMIND_IMAGE"
    kurtosis run --enclave "$KURTOSIS_ENCLAVE" "$EEZ_CI_RESULT_DIR/late-package" \
        --args-file "$EEZ_CI_RESULT_DIR/late-package/args.json"
    verify nethermind-l2-late fresh-follower 1 "$height"
    if [[ "${EEZ_PROFILE:?}" == rollup0 ]]; then
        EEZ_CONTROL_ENDPOINT="$(http_url "$EEZ_DEVNET_PROOF_SIGNER_GRPC")"
        export EEZ_CONTROL_ENDPOINT
        python3 "$HERE/controls.py"
        (
            cd "$EEZ_UPSTREAM"
            control_binary="$(jq -er '.nethermind_streaming_controls' "$EEZ_CI_RESULT_DIR/test-binaries.json")"
            timeout 5m "$EEZ_UPSTREAM/$control_binary" --nocapture
        )
        jq -e --slurpfile input "$EEZ_CI_RESULT_DIR/streaming-controls-input.json" '.result == "pass"
            and .anchor_hash == $input[0].anchor_hash and .blocks == [$input[0].blocks[] | {number, hash, state_root}]
            and .checks == ["disconnect-resume", "rewind-reexecute", "pipelined-cancel", "cancelled-resume-rejected",
            "independent-session"]' "$EEZ_CI_RESULT_DIR/streaming-controls-probe.json" >/dev/null
    fi
else
    minimum=1
    if [[ "$phase" == verify-eezl2-deployment ]]; then minimum=0; fi
    verify nethermind-l2 "$phase" "$minimum" 1
    if [[ "${EEZ_CAPTURE:-0}" == 1 && "$phase" == verify-cross-chain-waves ]]; then
        [[ "${EEZ_PROFILE:?}" == rollupx && "${EEZ_SUITE:?}" == wave-mixed ]] \
            || { echo "EEZ_CAPTURE is only supported for rollupx wave-mixed" >&2; exit 1; }
        l1_genesis="$(mktemp -d)"
        kurtosis files download "$KURTOSIS_ENCLAVE" el_cl_genesis_data "$l1_genesis" >/dev/null
        beacon="$(kurtosis port print "$KURTOSIS_ENCLAVE" cl-1-lighthouse-reth http)"
        beacon="$(http_url "$beacon")"
        python3 "$HERE/capture.py" --l1 "$EEZ_DEVNET_L1_RPC" --l2 "$EEZ_DEVNET_L2_RPC" --beacon "$beacon" \
            --registry-call "$(cast calldata 'rollups(uint64)' "$EEZ_ROLLUP_ID")" \
            --batch-topic "$(cast keccak 'BatchPosted(bytes32,uint64[])')" \
            --deployment "$deployment" --l1-genesis "$l1_genesis/genesis.json" \
            --observation "$EEZ_CI_RESULT_DIR/$phase.json" --output "$EEZ_CI_RESULT_DIR/capture"
    fi
fi
