# Keccak

Proofs about `Nethermind.Core.Crypto.KeccakHash` against leanVM's Keccak-f[1600] statement
(`Specs/LeanVm/Keccak.lean`).

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `RoundConstantsSpan-scalar` | `KeccakHash::get_RoundConstantsSpan()` | `KeccakProof.RoundConstants.scalar_correctness` |

From any well-formed memory with a valid static world, the getter returns, without fault and
without changing caller memory, a span of 24 `ulong`s over static data whose 192 bytes are
leanVM's `keccakRC`, little-endian. The scalar, Arm and AVX2 permutations read their round
constants through this span; the AVX-512VL paths still read the `RoundConstants` array copied from
it. Axioms: `propext`, `Classical.choice`, `Quot.sound`.

`Round.lean` proves that one round in the lane order and expression shape of `AbsorbBlocksScalar`
equals leanVM's `Keccak.round`, and that 24 of them are `keccakF1600`.

The permutation itself (`AbsorbBlocksScalar` reached through `KeccakF1600Scalar`) is not gated
yet.

## Assumptions

`KeccakHash` is assumed initialized: its static constructor is outside the extraction.

## Spec pin

`Specs/LeanVm/Keccak.lean` is `formal/Statement/Keccak.lean` from
[leanEthereum/leanVM](https://github.com/leanEthereum/leanVM) at
`7ae421fbc928e4e561daef4afee31d809a3e180d`, copied verbatim under leanVM's licence (MIT or
Apache-2.0, `Specs/LeanVm/LICENSE-*`). It is vendored because leanVM's `formal/` targets Lean 4.36.0;
the file imports only Lean core and builds on 4.35.0.

## Cost

With LeanCIL's library cached, the round-constant gate takes about 30 seconds and 1.7 GB.
