# Vendored leanSPHINCS

The managed leanSPHINCS verifier and the Keccak-f[1600] engine under it, from
[nethermind-pq](https://github.com/NethermindEth/nethermind-pq) (see `NOTICE` for the commit). It backs
`ManagedLeanSphincsVerifier`. `LeanSphincsPrivateKey.cs` is compiled into the tests only.

Local edits, each required to build here: an SPDX header on every file, `internal` instead of `public` on the
top-level types, and the `using` directives that nethermind-pq gets from `ImplicitUsings`.

To resync, copy the files listed in `NOTICE` from the new commit, reapply those edits and update the commit in `NOTICE`.
