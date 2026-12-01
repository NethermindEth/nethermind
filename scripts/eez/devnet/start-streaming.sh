#!/usr/bin/env bash
set -euo pipefail
umask 077
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
profile="${EEZ_CI_PROFILE:-rollup0}"
prover_args=()
if [[ "$#" -lt 2 || "$1" != --listen-addr=0.0.0.0:50061 || "$2" != --chain-config=/out/l2-genesis.json ]]; then
    echo "upstream prover arguments changed" >&2
    exit 1
fi
if [[ "$profile" == rollup0 ]]; then
    if [[ "$#" != 2 ]]; then echo "upstream prover arguments changed" >&2; exit 1; fi
elif [[ "$profile" == rollupx ]]; then
    if [[ "$#" -lt 3 || "$#" -gt 4 || "$3" != --l1-chain-config=/genesis/genesis.json ]]; then
        echo "upstream prover arguments changed" >&2
        exit 1
    fi
    if [[ "$#" == 4 ]]; then
        if [[ ! "$4" =~ ^--max-request-blocks=[1-9][0-9]{0,8}$ ]]; then
            echo "upstream prover arguments changed" >&2
            exit 1
        fi
        prover_args+=("$4")
    fi
else
    echo "unexpected live profile" >&2
    exit 1
fi
stream="${EEZ_KEYSTORE_DIRECTORY:?}/streaming"
mkdir -p "$stream"
openssl rand -base64 32 > "$stream/password"
if [[ -n "${EEZ_PROOF_SIGNER_TLS_DIR:-}" ]]; then
    [[ "$profile" == rollupx ]] || { echo "unexpected upstream prover TLS profile" >&2; exit 1; }
    tls="$EEZ_PROOF_SIGNER_TLS_DIR"
    openssl pkcs12 -export -inkey "$tls/key.pem" -in "$tls/cert.pem" \
        -out "$stream/server.pfx" -passout "file:$stream/password"
    openssl x509 -in "$tls/composer.pem" -outform DER -out "$stream/client.cer"
    fingerprint="$(sha256sum "$stream/client.cer" | cut -d' ' -f1)"
    grep -Fxq "$fingerprint" "$tls/allowed-clients.sha256" ||
        { echo "composer certificate differs from the upstream allowlist" >&2; exit 1; }
else
    tls=
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=eez-ci-server \
        -addext subjectAltName=DNS:eez-ci-server -addext extendedKeyUsage=serverAuth \
        -keyout "$stream/server.key" -out "$stream/server.crt" 2>/dev/null
    openssl pkcs12 -export -inkey "$stream/server.key" -in "$stream/server.crt" \
        -out "$stream/server.pfx" -passout "file:$stream/password"
    openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=eez-ci-composer \
        -addext extendedKeyUsage=clientAuth -keyout "$stream/client.key" -out "$stream/client.crt" 2>/dev/null
    openssl x509 -in "$stream/client.crt" -outform DER -out "$stream/client.cer"
    cat "$stream/client.crt" "$stream/client.key" > "$stream/client.pem"
fi
if [[ "$profile" == rollupx ]]; then
    l1_chain_id="$(jq -er '.config.chainId | select(type == "number" and . > 0 and . == floor)' /genesis/genesis.json)"
    jq -n --argjson l1ChainId "$l1_chain_id" --arg registry "${EEZ_REGISTRY_ADDRESS:?}" \
        --arg manager "${EEZ_ROLLUP_MANAGER_ADDRESS:?}" --arg genesis "${EEZ_INITIAL_BLOCK_HASH:?}" \
        '{profile: "rollupx-native", listenAddress: "127.0.0.1:50062",
        l1ChainId: $l1ChainId, registry: $registry, manager: $manager, l2GenesisHash: $genesis,
        l1ChainConfigPath: "/genesis/genesis.json",
        serverCertificate: "server.pfx", serverPasswordFile: "password", composerCertificates: ["client.cer"],
        maxSessionsPerOwner: 4, maxReservedBytes: 2147483648}' > "$stream/config.json"
else
    jq -n '{profile: "rollup0-conditional", listenAddress: "127.0.0.1:50062",
        serverCertificate: "server.pfx", serverPasswordFile: "password", composerCertificates: ["client.cer"],
        maxSessionsPerOwner: 4, maxReservedBytes: 2147483648}' > "$stream/config.json"
fi
wire="${EEZ_STREAMING_WIRE:-}"
if [[ -z "$wire" ]]; then
    if [[ "$profile" == rollup0 ]]; then wire=prove.v1; else wire=prove.v2; fi
fi
case "$wire" in
    prove.v1) allowed_paths=/prove.v1.Prover/ProveStream ;;
    prove.v2) allowed_paths="/prove.v2.Prover/ProveStream /prove.v2.Prover/Capabilities" ;;
    *) echo "unsupported streaming protocol" >&2; exit 1 ;;
esac
if [[ "$profile" == rollupx && "$wire" != prove.v2 ]]; then echo "unsupported native streaming protocol" >&2; exit 1; fi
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
    http-request set-uri https://eez-ci-server%[pathq]
    server candidate 127.0.0.1:50062 ssl alpn h2 verify required ca-file $stream/server.crt verifyhost eez-ci-server sni str(eez-ci-server) crt $stream/client.pem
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
"$HERE/nethermind-eez-attester" --listen-addr=127.0.0.1:50063 \
    --chain-config=/out/l2-genesis.json --streaming-config="$stream/config.json" "${prover_args[@]}" &
prover_pid=$!
deadline=$((SECONDS + 60))
prover_ready() {
    if [[ -n "$tls" ]]; then
        # Only the composer has its client key. Kestrel authenticates it through the TCP proxy.
        (exec 3<>/dev/tcp/127.0.0.1/50062) 2>/dev/null
    else
        timeout 5s openssl s_client -no_ign_eof -verify_return_error \
            -connect 127.0.0.1:50062 -servername eez-ci-server -verify_hostname eez-ci-server \
            -CAfile "$stream/server.crt" -cert "$stream/client.crt" -key "$stream/client.key" -alpn h2 \
            </dev/null > "$stream/backend-ready.log" 2>&1 && grep -Fq 'ALPN protocol: h2' "$stream/backend-ready.log"
    fi
}
until prover_ready; do
    if ! kill -0 "$prover_pid" 2>/dev/null || ((SECONDS >= deadline)); then
        echo "streaming prover TLS backend did not become ready" >&2
        if [[ -f "$stream/backend-ready.log" ]]; then
            grep -E '^(connect:|verify error:|Verification error:|ALPN protocol:|No ALPN negotiated)' "$stream/backend-ready.log" >&2 || true
        fi
        exit 1
    fi
    sleep 0.1
done
if [[ -n "$tls" ]]; then
    printf '%s\n' 'streaming prover TLS passthrough backend is ready'
else
    printf '%s\n' 'streaming prover TLS backend is ready'
fi
haproxy -db -f "$stream/haproxy.cfg" > "$stream/haproxy.log" 2>&1 &
proxy_pid=$!
set +e
wait -n "$prover_pid" "$proxy_pid"
status=$?
set -e
if [[ "$status" == 0 ]]; then status=1; fi
exit "$status"
