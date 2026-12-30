#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
case "${EEZ_SUITE:?}" in
    embedded-*) bash "$HERE/embedded.sh" ;;
    quorum)
        image="nethermind-eez-prover:quorum-${GITHUB_RUN_ID:?}"
        docker build --build-arg PROFILE="${EEZ_PROFILE:?}" --build-arg BASE_IMAGE="${EEZ_NETHERMIND_PROVER_BASE_IMAGE:?}" \
            -t "$image" -f "$HERE/Dockerfile.prover" "$HERE"
        dotnet run --file "$HERE/quorum.cs" -- "$image"
        ;;
    contracts) cd "${EEZ_UPSTREAM:?}" && timeout 10m forge test --root contracts --json > "$EEZ_CI_RESULT_DIR/contracts.json" \
        && test -s "$EEZ_CI_RESULT_DIR/contracts.json" ;;
    *) bash "$HERE/run.sh" ;;
esac
