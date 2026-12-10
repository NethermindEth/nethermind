# Vendored leanSPHINCS

The managed leanSPHINCS verifier and the Keccak engine under it, from
[nethermind-pq](https://github.com/NethermindEth/nethermind-pq). leanSPHINCS is the scheme of
[ethereum/lean-sphincs](https://github.com/ethereum/lean-sphincs) at 164608f (`LeanSphincsN18`), taken from
nethermind-pq#5 (branch `feature/leansphincs-ethereum-params` of `Marchhill/nethermind-pq`, commit `f0ee3aced4`). The
Keccak-f[1600] kernels are from nethermind-pq#3 (branch `perf/arm64-neon-keccak`, commit `87ac29a2d7`), whose Arm64
path #5 does not have yet; `Keccak.cs` is the same in both. Neither is merged upstream; full hashes are in `NOTICE`.
It backs `ManagedLeanSphincsVerifier`. `LeanSphincsN18PrivateKey.cs` and `LeanSphincsN18Signer.cs` are compiled into
the tests only. Upstream code the node does not call is kept verbatim so that a resync stays a copy.

Local edits, each required to build here: an SPDX header on every file, `internal` instead of `public` on the
top-level types, and the `using` directives that nethermind-pq gets from `ImplicitUsings`.
`Hashing/Keccak.zkevm.cs` is local: the zkEVM guest builds it instead of the vendored `Hashing/*.cs`, so every hash of
the verifier runs on the zkVM's Keccak-f accelerator.

To resync, copy the files listed in `NOTICE` from the new commits, reapply those edits and update the commits in `NOTICE`.
