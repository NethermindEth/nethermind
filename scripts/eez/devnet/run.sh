#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
: "${EEZ_UPSTREAM:?}"
: "${EEZ_CI_RESULT_DIR:?}"
: "${EEZ_RUNTIME_DIR:?}"
: "${EEZ_NETHERMIND_BASE_IMAGE:?}"
: "${EEZ_NETHERMIND_PROVER_BASE_IMAGE:?}"
profile="${EEZ_PROFILE:?}"
suffix="${GITHUB_RUN_ID:?}-${GITHUB_RUN_ATTEMPT:?}-$profile-${EEZ_SUITE:?}"
export KURTOSIS_ENCLAVE="eez-nm-$suffix"
export EEZ_NODE_IMAGE="eez-composer:$suffix"
export EEZ_PROOF_SIGNER_IMAGE="eez-proof-signer:$suffix"
export EEZ_DEPLOY_IMAGE="eez-deploy:$suffix"
export EEZ_NETHERMIND_IMAGE="eez-nethermind:$suffix"
export NETHERMIND_OBSERVE_SCRIPT="$HERE/observe.sh"
export EEZ_PREBUILT_BIN_DIR="$EEZ_RUNTIME_DIR"
export KURTOSIS_PRIVILEGED=0
export EEZ_PRUNE_BUILD_CACHE=0
export EEZ_SKIP_PROOF_SIGNER_BUILD=1
export EEZ_SKIP_NODE_BUILD=1
export EEZ_SKIP_DEPLOY_BUILD=1
docker tag "$(jq -er '.node' "$EEZ_CI_RESULT_DIR/prepared-images.json")" "$EEZ_NODE_IMAGE"
docker tag "$(jq -er '.deploy' "$EEZ_CI_RESULT_DIR/prepared-images.json")" "$EEZ_DEPLOY_IMAGE"
cleanup() {
    local status=$?
    trap - EXIT
    for service in nethermind-l2 nethermind-l2-late eez-proof-signer eez-node; do
        if [[ ! -s "$EEZ_CI_RESULT_DIR/$service.log" ]]; then
            timeout 20s kurtosis service logs --all "$KURTOSIS_ENCLAVE" "$service" > "$EEZ_CI_RESULT_DIR/$service.log" 2>&1 || true
        fi
    done
    kurtosis enclave rm -f "$KURTOSIS_ENCLAVE" || true
    docker image rm "$EEZ_NODE_IMAGE" "$EEZ_PROOF_SIGNER_IMAGE" "$EEZ_DEPLOY_IMAGE" \
        "$EEZ_NETHERMIND_IMAGE" "$EEZ_NETHERMIND_BASE_IMAGE" "$EEZ_NETHERMIND_PROVER_BASE_IMAGE" || true
    exit "$status"
}
trap cleanup EXIT
if [[ "$profile" == rollupx ]]; then
    export EEZ_CAUSAL_VERIFIER_BIN="$EEZ_RUNTIME_DIR/e2e-causal-verify"
    export EEZ_BLOB_VERIFIER_BIN="$EEZ_RUNTIME_DIR/verify_blob_evidence"
fi
docker build --build-arg PROFILE="$profile" --build-arg BASE_IMAGE="$EEZ_NETHERMIND_PROVER_BASE_IMAGE" \
    -f "$HERE/Dockerfile.prover" -t "$EEZ_PROOF_SIGNER_IMAGE" "$HERE"
docker build --build-arg PROFILE="$profile" --build-arg BASE_IMAGE="$EEZ_NETHERMIND_BASE_IMAGE" \
    -f "$HERE/Dockerfile" -t "$EEZ_NETHERMIND_IMAGE" "$HERE"
python3 "$HERE/prepare.py" prepare --upstream "$EEZ_UPSTREAM" --output "$EEZ_CI_RESULT_DIR/ci-args-template.yaml" \
    --node-image "$EEZ_NODE_IMAGE" --signer-image "$EEZ_PROOF_SIGNER_IMAGE" \
    --deploy-image "$EEZ_DEPLOY_IMAGE" --follower-image "$EEZ_NETHERMIND_IMAGE"
export KURTOSIS_ARGS_FILE="$EEZ_CI_RESULT_DIR/ci-args-template.yaml"
run_timeout=13m
if [[ "$profile" == rollupx ]]; then
    run_timeout=19m
    if [[ "$EEZ_SUITE" == protocol ]]; then run_timeout=56m; fi
fi
timeout --kill-after=5s "$run_timeout" bash "$EEZ_UPSTREAM/testing/kurtosis/run-ci.sh"
jq -e '.result == "pass" and .proof_flow.signed_windows > 0 and .proof_flow.remote_attestations > 0' "$EEZ_CI_RESULT_DIR/result.json" >/dev/null
if [[ "$EEZ_SUITE" == composer ]]; then
    timeout --kill-after=5s 21m dotnet run --file "$HERE/composer.cs"
fi
