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
images=("$EEZ_PROOF_SIGNER_IMAGE" "$EEZ_NETHERMIND_IMAGE")
if [[ "$EEZ_SUITE" == composer ]]; then images+=("${EEZ_NETHERMIND_ROLE_IMAGE:?}"); fi
for image in "${images[@]}"; do
    [[ "$(docker image inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image")" == "${GITHUB_SHA:?}" ]] \
        || { echo "candidate image $image was not built from $GITHUB_SHA" >&2; exit 1; }
done
image_ids="$(docker image inspect --format '{{.Id}}' "${images[@]}")"
python3 "$HERE/prepare.py" prepare --upstream "$EEZ_UPSTREAM" --output "$EEZ_CI_RESULT_DIR/ci-args-template.yaml" \
    --node-image "$EEZ_NODE_IMAGE" --signer-image "$EEZ_PROOF_SIGNER_IMAGE" \
    --deploy-image "$EEZ_DEPLOY_IMAGE" --follower-image "$EEZ_NETHERMIND_IMAGE"
export KURTOSIS_ARGS_FILE="$EEZ_CI_RESULT_DIR/ci-args-template.yaml"
run_timeout=13m
driver="$EEZ_UPSTREAM/testing/kurtosis/run-ci.sh"
if [[ "$profile" == rollupx ]]; then
    run_timeout=19m
    if [[ "$EEZ_SUITE" == protocol ]]; then run_timeout=56m; fi
fi
case "$EEZ_SUITE" in
    r0-split) run_timeout=30m driver="$HERE/split.sh" ;;
    r0-split-mixed)
        export NETHERMIND_COMPOSER_CHECK="$HERE/split.sh"
        run_timeout=45m driver="$EEZ_UPSTREAM/testing/kurtosis/run-composers.sh"
        ;;
esac
timeout --kill-after=5s "$run_timeout" bash "$driver"
[[ "$(docker image inspect --format '{{.Id}}' "${images[@]}")" == "$image_ids" ]] \
    || { echo "candidate images were replaced during the upstream run" >&2; exit 1; }
if [[ "$EEZ_SUITE" == r0-split* ]]; then exit 0; fi
python3 "$HERE/prepare.py" check --revision "${EEZ_UPSTREAM_REVISION:?}" \
    --protocol "$(git -C "$EEZ_UPSTREAM" rev-parse HEAD:eez-core-protocol)"
if [[ "$EEZ_SUITE" == protocol ]]; then
    jq -e --arg commit "$(git -C "$EEZ_UPSTREAM" rev-parse HEAD:eez-core-protocol)" --arg profile "$profile" \
        '.protocol_commit == $commit and .failed == [] and (.passed | length) > 0 and ($profile == "rollup0"
        or .suite.complete and .evidence_complete and .accounting.valid
        and .causal_coverage.complete and .semantic_blob_coverage.complete)' \
        "$EEZ_CI_RESULT_DIR/protocol-e2e/summary.json" >/dev/null
fi
if [[ "$EEZ_SUITE" == composer ]]; then
    timeout --kill-after=5s 21m dotnet run --file "$HERE/composer.cs"
fi
