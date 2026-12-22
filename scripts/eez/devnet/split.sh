#!/usr/bin/env bash
# The Nethermind Rollup0 sequencer and composers in the upstream sequencer-and-composers lane, with the checks of
# run-composers.sh and verify-composers.sh that need no cross-chain front of a composer.
set -euo pipefail
export FOUNDRY_DISABLE_NIGHTLY_WARNING=1
K="${EEZ_UPSTREAM:?}/testing/kurtosis"
: "${KURTOSIS_ENCLAVE:?}" "${KURTOSIS_ARGS_FILE:?}" "${EEZ_CI_RESULT_DIR:?}"
# shellcheck source=/dev/null
source "$K/scripts/lib.sh"
mapfile -t composers < <(seq 1 "$(yaml_value composers)")
# Hardhat key 2, prefunded in the L2 genesis.
key=0x5de4111afa1a4b94908f83103eb1f1706367c2e68ca870fc3fb9a804cdab365a
cleanup() {
    local status=$? service
    trap - EXIT
    for service in eez-sequencer "${composers[@]/#/eez-composer-}" eez-l2-follower; do
        timeout 120s kurtosis service logs --all "$KURTOSIS_ENCLAVE" "$service" > "$EEZ_CI_RESULT_DIR/$service.log" 2>&1 || true
    done
    exit "$status"
}
url() {
    local value
    value="$(kurtosis port print "$KURTOSIS_ENCLAVE" "$1" "$2")"
    if [[ "$value" == http://* ]]; then echo "$value"; else echo "http://$value"; fi
}
wait_until() {
    local deadline=$((SECONDS + $1))
    shift
    until "$@"; do
        (( SECONDS < deadline )) || return 1
        sleep 3
    done
}
now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
sequencer_log() { docker logs --since "$1" "$(service_container eez-sequencer)" 2>&1 | strip_ansi; }
joined() { grep -qF "Composer composer-$1 joined" <<<"$(sequencer_log "$2")"; }
rejoined() {
    local since="$1" n
    shift
    for n in "$@"; do
        wait_until 600 joined "$n" "$since" || { echo "composer-$n did not join the sequencer" >&2; exit 1; }
    done
}
landed() { [[ "$(receipt_status "$1" "$2")" == 1 ]]; }
same_block_seen() {
    local receipt
    receipt="$(cast receipt "$1" --json --rpc-url "$2" 2>/dev/null)" || return 1
    jq -e --arg hash "$3" '.blockHash == $hash and .status == "0x1"' <<<"$receipt" >/dev/null
}
# A pure L2 tx sent only to composer $1 must land in a block that composer built, and every composer must follow it.
built_by() {
    local rpc nonce raw hash receipt block block_hash header miner n
    rpc="$(url "eez-composer-$1" l2-rpc)"
    nonce="$(retry cast nonce "$(cast wallet address --private-key "$key")" --rpc-url "$sequencer")"
    raw="$(cast mktx --chain-id "$chain_id" --private-key "$key" --nonce "$nonce" --gas-limit 21000 \
        --gas-price "$(gas_price_for "$rpc")" --priority-gas-price "$PRIORITY_GAS_PRICE" \
        --value "$2" 0x2222222222222222222222222222222222222222)"
    hash="$(cast keccak "$raw")"
    retry cast publish "$raw" --rpc-url "$rpc" >/dev/null
    wait_until 600 landed "$hash" "$sequencer" || { echo "$hash sent to composer-$1 did not land" >&2; exit 1; }
    receipt="$(cast receipt "$hash" --json --rpc-url "$sequencer")"
    block="$(jq -er '.blockNumber' <<<"$receipt")"
    header="$(cast block "$block" --json --rpc-url "$sequencer")"
    block_hash="$(jq -er '.hash' <<<"$header")"
    [[ "$(jq -er '.blockHash' <<<"$receipt")" == "$block_hash" ]] \
        || { echo "$hash is not in the canonical block $block" >&2; exit 1; }
    miner="$(jq -er '.miner' <<<"$header")"
    [[ "${miner,,}" == "$(printf '0x%036dc00%d' 0 "$1")" ]] \
        || { echo "$hash landed in block $block of $miner, not of composer-$1" >&2; exit 1; }
    for n in "${composers[@]}"; do
        wait_until 120 same_block_seen "$hash" "$(url "eez-composer-$n" l2-rpc)" "$block_hash" \
            || { echo "composer-$n did not follow block $block" >&2; exit 1; }
    done
    built_height="$block"
    echo "composer-$1 built block $block with $hash"
}

if (( $# == 1 )); then
    sequencer="$(url eez-sequencer l2-rpc)"
    chain_id="$(cast chain-id --rpc-url "$sequencer")"
    built_by "$1" 100
    exit 0
fi

trap cleanup EXIT
value=0
bash "$K/start.sh" "$KURTOSIS_ARGS_FILE"
started="$(docker inspect -f '{{.State.StartedAt}}' "$(service_container eez-sequencer)")"
rejoined "$started" "${composers[@]}"
grep -qF "with mutual TLS." <<<"$(sequencer_log "$started")" || { echo "the sequencer serves compose.v1 without mutual TLS" >&2; exit 1; }
sequencer="$(url eez-sequencer l2-rpc)"
chain_id="$(cast chain-id --rpc-url "$sequencer")"
L2="$sequencer" bash "$K/scripts/verify-eezl2-deployment.sh"
for n in "${composers[@]}"; do built_by "$n" "$((++value))"; done

since="$(now)"
kurtosis service stop "$KURTOSIS_ENCLAVE" eez-composer-1 >/dev/null
kurtosis service start "$KURTOSIS_ENCLAVE" eez-composer-1 >/dev/null
rejoined "$since" 1
built_by 1 "$((++value))"

safe_reached() {
    local height
    height="$(cast block safe --field number --rpc-url "$sequencer")" || return 1
    (( height >= built_height ))
}
wait_until 120 safe_reached || { echo "block $built_height did not become safe before restarting the sequencer" >&2; exit 1; }
safe="$(cast block safe --json --rpc-url "$sequencer")"
safe_number="$(jq -r '.number' <<<"$safe")"
safe_hash="$(jq -r '.hash' <<<"$safe")"
l1="$(url el-1-reth-lighthouse rpc)"
l1_height="$(cast block-number --rpc-url "$l1")"
l1_moved() { (( $(cast block-number --rpc-url "$l1" 2>/dev/null || echo 0) > l1_height )); }
safe_kept() { [[ "$(cast block "$safe_number" --field hash --rpc-url "$sequencer" 2>/dev/null || true)" == "$safe_hash" ]]; }
kurtosis service stop "$KURTOSIS_ENCLAVE" eez-sequencer >/dev/null
wait_until 120 l1_moved || { echo "L1 did not move past $l1_height while the sequencer was down" >&2; exit 1; }
since="$(now)"
kurtosis service start "$KURTOSIS_ENCLAVE" eez-sequencer >/dev/null
sequencer="$(url eez-sequencer l2-rpc)"
wait_until 600 safe_kept || { echo "safe block $safe_number lost its hash $safe_hash across the sequencer's restart" >&2; exit 1; }
rejoined "$since" "${composers[@]}"
for n in "${composers[@]}"; do built_by "$n" "$((++value))"; done

EEZ_DEVNET_L2_RPC="$sequencer" bash "$K/scripts/verify-follower.sh"
echo "Nethermind sequencer and ${#composers[@]} composers passed"
