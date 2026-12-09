# Vendored leanSPHINCS

The managed leanSPHINCS verifier and the Keccak-f[1600] engine under it, from
[nethermind-pq](https://github.com/NethermindEth/nethermind-pq), taken from nethermind-pq#3 (not yet merged upstream):
branch `perf/arm64-neon-keccak` of `Marchhill/nethermind-pq`, commit `87ac29a2d7` (full hash in `NOTICE`). It backs
`ManagedLeanSphincsVerifier`. `LeanSphincsPrivateKey.cs` is compiled into the tests only. Upstream code the node does
not call (batch verification, the extra permuters) is kept verbatim so that a resync stays a copy.

Local edits, each required to build here: an SPDX header on every file, `internal` instead of `public` on the
top-level types, and the `using` directives that nethermind-pq gets from `ImplicitUsings`.

To resync, copy the files listed in `NOTICE` from the new commit, reapply those edits and update the commit in `NOTICE`.
