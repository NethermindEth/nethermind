#!/usr/bin/env bash
set -euo pipefail
umask 077
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
: "${EEZ_PROOF_SIGNER_KEY:?}" "${EEZ_ATTESTER_ADDRESS:?}" "${EEZ_PROOF_SYSTEM:?}" "${EEZ_VKEY:?}" "${EEZ_ROLLUP_ID:?}"
export EEZ_KEYSTORE_DIRECTORY=/data/keystore EEZ_KEYSTORE_PASSWORD_FILE=/data/password EEZ_SKIP_CONSENSUS_LAYER_CALLS=true
export EEZ_L2_BLOCK_TIME_SECS="${EEZ_L2_BLOCK_TIME_SECS:-2}"
mkdir -p "$EEZ_KEYSTORE_DIRECTORY"
[[ -f "$EEZ_KEYSTORE_PASSWORD_FILE" ]] || printf '%s\n' 'ci-only-public-devnet-key' > "$EEZ_KEYSTORE_PASSWORD_FILE"
imported="$(printf '%s' "$EEZ_PROOF_SIGNER_KEY" | "$HERE/nethermind-eez-attester" keystore-import \
    --keystore-directory "$EEZ_KEYSTORE_DIRECTORY" --password-file "$EEZ_KEYSTORE_PASSWORD_FILE" | tail -n 1)"
if [[ "${imported,,}" != "${EEZ_ATTESTER_ADDRESS,,}" ]]; then
    echo "imported attester does not match the deployed proof system signer" >&2
    exit 1
fi
unset EEZ_PROOF_SIGNER_KEY
profile="${EEZ_CI_PROFILE:?}"
expected=(--listen-addr=0.0.0.0:50061 --chain-config=/out/l2-genesis.json)
if [[ "$profile" == rollupx ]]; then expected+=(--l1-chain-config=/genesis/genesis.json); fi
prover_args=("${@:${#expected[@]}+1}")
if [[ "${*:1:${#expected[@]}}" != "${expected[*]}" || "${#prover_args[@]}" -gt 1 ]] ||
    [[ "${#prover_args[@]}" == 1 && ( "$profile" != rollupx || ! "${prover_args[0]}" =~ ^--max-request-blocks=[1-9][0-9]{0,8}$ ) ]]; then
    echo "upstream prover arguments changed" >&2
    exit 1
fi
if [[ "$profile" == rollupx ]]; then
    prover_args=(--l1-chain-config=/genesis/genesis.json "${prover_args[@]}")
    : "${EEZ_REGISTRY_ADDRESS:?}" "${EEZ_ROLLUP_MANAGER_ADDRESS:?}"
fi
stream="$EEZ_KEYSTORE_DIRECTORY/streaming"
mkdir -p "$stream"
tls="${EEZ_PROOF_SIGNER_TLS_DIR:-}"
if [[ -n "$tls" && "$profile" != rollupx ]]; then echo "unexpected upstream prover TLS profile" >&2; exit 1; fi
allowed_paths=/prove.v1.Prover/ProveStream
if [[ "$profile" == rollupx ]]; then allowed_paths="/prove.v2.Prover/ProveStream /prove.v2.Prover/Capabilities"; fi
frontend_bind="${EEZ_CI_H2C_BIND:-:50061}"
if [[ "$frontend_bind" != :50061 ]] &&
    [[ ! "$frontend_bind" =~ ^127\.0\.0\.1:([1-9][0-9]{0,4})$ || "${BASH_REMATCH[1]}" -gt 65535 ]]; then
    echo "expected a loopback CI streaming endpoint" >&2
    exit 1
fi
if [[ -n "$tls" ]]; then
    cat > "$stream/haproxy.cfg" <<EOF
global
    maxconn 8
defaults
    mode tcp
    timeout connect 5s
    timeout client 120s
    timeout server 120s
frontend composer
    bind $frontend_bind
    default_backend prover
backend prover
    server candidate 127.0.0.1:50062
EOF
else
    cat > "$stream/haproxy.cfg" <<EOF
global
    maxconn 8
    log stdout format raw local0
defaults
    mode http
    log global
    option httplog
    timeout connect 5s
    timeout client 120s
    timeout server 120s
frontend composer
    bind $frontend_bind proto h2
    http-request deny unless { path $allowed_paths }
    default_backend prover
backend prover
    server candidate 127.0.0.1:50062 proto h2
EOF
fi
haproxy -c -f "$stream/haproxy.cfg"
prover_pid=
proxy_pid=
cleanup() {
    trap - EXIT INT TERM
    if [[ -n "$proxy_pid" ]]; then kill "$proxy_pid" 2>/dev/null || true; fi
    if [[ -n "$prover_pid" ]]; then kill "$prover_pid" 2>/dev/null || true; fi
    for ((attempt=0; attempt<50; attempt++)); do
        if [[ -z "$(jobs -pr)" ]]; then break; fi
        sleep 0.1
    done
    for child in $(jobs -pr); do kill -KILL "$child" 2>/dev/null || true; done
    wait || true
    if [[ -s "$stream/haproxy.log" ]]; then
        sed 's/^/[eez-ci-proxy] /' "$stream/haproxy.log" >&2
    fi
}
trap cleanup EXIT
trap 'exit 143' TERM
trap 'exit 130' INT
"$HERE/nethermind-eez-attester" --listen-addr=127.0.0.1:50062 \
    --chain-config=/out/l2-genesis.json "${prover_args[@]}" &
prover_pid=$!
deadline=$((SECONDS + 60))
until (exec 3<>/dev/tcp/127.0.0.1/50062) 2>/dev/null; do
    if ! kill -0 "$prover_pid" 2>/dev/null || ((SECONDS >= deadline)); then
        echo "streaming prover backend did not become ready" >&2
        exit 1
    fi
    sleep 0.1
done
if [[ -n "$tls" ]]; then
    printf '%s\n' 'streaming prover TLS passthrough backend is ready'
else
    printf '%s\n' 'streaming prover h2c backend is ready'
fi
haproxy -db -f "$stream/haproxy.cfg" > "$stream/haproxy.log" 2>&1 &
proxy_pid=$!
set +e
wait -n "$prover_pid" "$proxy_pid"
status=$?
set -e
if [[ "$status" == 0 ]]; then status=1; fi
exit "$status"
