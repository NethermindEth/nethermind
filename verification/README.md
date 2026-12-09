# Keccak verification

Machine-checked proofs, with [LeanCIL](https://github.com/NethermindEth/LeanCIL), about the compiled
`Nethermind.Core` Keccak code against leanVM's Keccak-f[1600] statement. The layout follows
NethermindEth/int256's `verification/`.

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `RoundConstantsSpan-scalar` | `KeccakHash::get_RoundConstantsSpan()` | `KeccakProof.RoundConstants.scalar_correctness` |

From any well-formed memory with a valid static world, the getter returns, without fault and
without changing caller memory, a span of 24 `ulong`s over static data whose 192 bytes are
leanVM's `keccakRC`, little-endian. The scalar, Arm and AVX2 permutations read their round
constants through this span; the AVX-512VL paths still read the `RoundConstants` array copied from
it. Axioms: `propext`, `Classical.choice`, `Quot.sound`.

The permutation itself (`AbsorbBlocksScalar` reached through `KeccakF1600Scalar`) is not proved
yet. Its extraction is admitted by LeanCIL, and a proof steps through frame entry, this getter
call and the 25 lane loads into the first round, but the round loop still needs an invariant
over the 25 symbolic lanes; stepping one round body costs about 2 minutes and 2.2 GB.

## Pins

- LeanCIL `b3e1a935a6339c974c0f3b318547d1da210486dd` (Lean 4.35.0, .NET SDK 11.0.100).
- `Statement/Keccak.lean` is `formal/Statement/Keccak.lean` from
  [leanEthereum/leanVM](https://github.com/leanEthereum/leanVM) at
  `7ae421fbc928e4e561daef4afee31d809a3e180d`, copied verbatim under leanVM's licence (MIT or
  Apache-2.0, `Statement/LICENSE-*`). It is vendored because leanVM's `formal/` targets Lean
  4.36.0; the file imports only Lean core and builds on 4.35.0.

## Run

Install elan, .NET SDK 11.0.100 and the `leancil` tool built from the pinned revision.

```bash
dotnet build src/Nethermind/Nethermind.Core/Nethermind.Core.csproj -c release

cd verification
lake build
leancil gates gates.json
```

`leancil gates` extracts each gate's method from the Release assembly, checks the proof in a clean
package and audits its axioms. `Nethermind.Core.Crypto.KeccakHash` is assumed initialized: its
static constructor is outside the extraction. A cold run first builds LeanCIL's certified library
(about 7 minutes); with it cached the gate takes about 30 seconds and 1.7 GB. No CI workflow runs
the gate yet.
