#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "${EEZ_UPSTREAM:?}"
mkdir -p "${EEZ_RUNTIME_DIR:?}"
python3 "$HERE/embedded.py" prepare --upstream "$EEZ_UPSTREAM"
if [[ "${EEZ_PROFILE:?}" == rollup0 ]]; then
    cp "$HERE/controls.rs" crates/eez-node-e2e/tests/nethermind_streaming_controls.rs
    cargo build --locked --profile ci-e2e -p eez-node-e2e -p eez-node -p eez-follower --bins --examples \
        --message-format=json-render-diagnostics --test e2e --test durability --test resumption --test resumption_append \
        --test native_system --test contract_post --test partial_consumption --test nethermind_streaming_controls \
        > "$EEZ_CI_RESULT_DIR/test-build.jsonl"
    bash scripts/provers-cargo.sh build --profile ci-e2e --target-dir target -p eez-prover-stateless --bin eez-proof-signer
    bash scripts/provers-cargo.sh --stateful build --profile ci-e2e --target-dir target -p eez-prover-stateful --bin eez-prover-stateful
    cp target/ci-e2e/eez-composer target/ci-e2e/eez-sequencer target/ci-e2e/eez-follower target/ci-e2e/eez-proof-signer \
        target/ci-e2e/eez-prover-stateful "$EEZ_RUNTIME_DIR/"
    cp target/ci-e2e/examples/genesis_state_root "$EEZ_RUNTIME_DIR/eez-genesis-state-root"
    cp target/ci-e2e/examples/genesis_block_hash "$EEZ_RUNTIME_DIR/eez-genesis-block-hash"
else
    CARGO_PROFILE_DEV_DEBUG=0 CARGO_PROFILE_DEV_SPLIT_DEBUGINFO=off \
        cargo build --locked -p eez-node-e2e --test node_e2e --message-format=json-render-diagnostics \
        > "$EEZ_CI_RESULT_DIR/test-build.jsonl"
    rust_image="$(sed -n 's/^ARG RUST_IMAGE=//p' Dockerfile.runtime)"
    docker run --rm -v "$EEZ_UPSTREAM:/build" -v "$EEZ_RUNTIME_DIR:/out" -w /build "$rust_image" bash -euo pipefail -c '
      apt-get update
      apt-get install -y clang libclang-dev pkg-config libssl-dev cmake protobuf-compiler mold
      bash scripts/ci/install-llvm.sh
      for llvm in 22 23; do
        prefix="/usr/lib/llvm-$llvm"
        if [[ -x "$prefix/bin/llvm-config" ]]; then
          export "LLVM_SYS_${llvm}1_PREFIX=$prefix" PATH="$prefix/bin:$PATH"
        fi
      done
      export RUST_MIN_STACK=16777216 RUSTFLAGS="-C link-arg=-fuse-ld=mold"
      git config --global --add safe.directory "*"
      cargo build --locked --release -p eez-node -p eez-follower -p eez-proof-signer -p eez-protocol -p eez-l1 \
        --bin eez-composer --bin eez-follower --bin eez-proof-signer \
        --example genesis_state_root --example genesis_block_hash --example e2e-causal-verify --example verify_blob_evidence
      cp target/release/eez-composer target/release/eez-follower target/release/eez-proof-signer /out/
      cp target/release/examples/e2e-causal-verify target/release/examples/verify_blob_evidence /out/
      cp target/release/examples/genesis_state_root /out/eez-genesis-state-root
      cp target/release/examples/genesis_block_hash /out/eez-genesis-block-hash
    '
fi
python3 "$HERE/bundle.py" tests --directory "$EEZ_CI_RESULT_DIR"
