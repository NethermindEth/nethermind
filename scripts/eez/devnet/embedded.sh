#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
: "${EEZ_UPSTREAM:?}"
: "${EEZ_CI_RESULT_DIR:?}"
: "${EEZ_RUNTIME_DIR:?}"
: "${EEZ_NETHERMIND_BASE_IMAGE:?}"
export EEZ_EMBEDDED_RESULTS="$EEZ_CI_RESULT_DIR/embedded"
export EEZ_EMBEDDED_SCRIPT="$HERE/embedded.py"
export EEZ_CANDIDATE_RUN="eez-embedded-${GITHUB_RUN_ID:?}-${GITHUB_RUN_ATTEMPT:?}"
export EEZ_CANDIDATE_IMAGE EEZ_CANDIDATE_USER
EEZ_CANDIDATE_IMAGE="$(docker image inspect --format '{{.Id}}' "$EEZ_NETHERMIND_BASE_IMAGE")"
EEZ_CANDIDATE_USER="$(id -u):$(id -g)"
export EEZ_TEST_PROOF_SIGNER_BIN="$EEZ_RUNTIME_DIR/eez-proof-signer"
export EEZ_TEST_LOG_DIR="$EEZ_EMBEDDED_RESULTS/logs"
mkdir -p "$EEZ_TEST_LOG_DIR"
cleanup() {
    local status=$?
    trap - EXIT
    while read -r container; do
        [[ -n "$container" ]] || continue
        docker logs "$container" > "$EEZ_EMBEDDED_RESULTS/$container.log" 2>&1 || true
        docker rm -f "$container" >/dev/null || true
    done < <(docker ps -aq --filter "label=nethermind.eez.run=$EEZ_CANDIDATE_RUN")
    exit "$status"
}
trap cleanup EXIT
cd "$EEZ_UPSTREAM"
suite="${EEZ_SUITE#embedded-}"
if [[ "$EEZ_PROFILE" == rollupx ]]; then
    export EEZ_TEST_PREBUILT=true EEZ_TEST_RUNTIME_BIN_DIR="$EEZ_RUNTIME_DIR" CARGO_MANIFEST_DIR="$EEZ_UPSTREAM/crates/eez-testkit"
    timeout 10m "$EEZ_UPSTREAM/$(jq -er '.node_e2e' "$EEZ_CI_RESULT_DIR/test-binaries.json")" "$suite::" --test-threads=1
else
    timeout 10m env "CARGO_BIN_EXE_eez-composer=$EEZ_RUNTIME_DIR/eez-composer" \
        "CARGO_BIN_EXE_eez-follower=$EEZ_RUNTIME_DIR/eez-follower" \
        "$EEZ_UPSTREAM/$(jq -er --arg suite "$suite" '.[$suite]' "$EEZ_CI_RESULT_DIR/test-binaries.json")" --test-threads=1
fi
python3 "$HERE/embedded.py" check
