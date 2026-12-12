# EEZ attester

The attester serves the reference prover streaming API on one listener (`--listen-addr`, `EEZ_PROOF_SIGNER_ADDR`):

- Rollup0 composers call `prove.v1.Prover/ProveStream`. Proofs are conditional on the parent. Proof arrays in the calldata are data, never evidence; every result is freshly signed.
- RollupX composers call `prove.v2.Prover/ProveStream` and `prove.v2.Prover/Capabilities`. Finalize checks the offline L1 header evidence in the stream.

The listener speaks HTTP/2. On a loopback address it accepts plaintext. To use mutual TLS, set
`--tls-dir` (`EEZ_PROOF_SIGNER_TLS_DIR`) to an absolute directory with these files:

- `cert.pem` and `key.pem`: the server certificate and its private key.
- `ca.pem`: the CA that signs composer client certificates.
- `allowed-clients.sha256`: one SHA-256 fingerprint of a granted client leaf per line.

The TLS handshake requires a client certificate with the client authentication usage that chains to `ca.pem`.
A valid leaf that is not granted gets `PERMISSION_DENIED` on every method.

RollupX refuses a non-loopback listener without TLS. Rollup0, as upstream, starts a plaintext non-loopback listener with a
warning; restrict that endpoint to authorized composers.

RollupX also needs the trusted L1 genesis (`--l1-chain-config`, `EEZ_L1_CHAIN_CONFIG`), the L1 registry
(`--registry-address`, `EEZ_REGISTRY_ADDRESS`) and the rollup manager (`--manager-address`, `EEZ_ROLLUP_MANAGER_ADDRESS`).
`--chain-config` is the complete L2 genesis JSON.

Session caps are fixed as upstream sets them: RollupX keeps 8 sessions and 8 streams; Rollup0 keeps 64 sessions and 128 streams.
At capacity, the oldest-created detached session of any owner is evicted. The stream cap answers with
`RESOURCE_EXHAUSTED`; TCP connections are not capped. `--max-request-blocks`, `--max-request-bytes` and
`--max-request-witness-items` bound one window.

For a Rollup0 chain that omits L1 consensus transitions, set `--skip-consensus-layer-calls=true`
(`EEZ_SKIP_CONSENSUS_LAYER_CALLS`) on every follower and prover, with the matching node setting `Eez.SkipConsensusLayerCalls=true`.
