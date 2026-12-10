# Verification

Machine-checked proofs, with [LeanCIL](https://github.com/NethermindEth/LeanCIL), about compiled
Nethermind methods. LeanCIL extracts a method's CIL from the Release assembly into Lean and checks a
proof against its semantics, so a proof is about the code that ships, not a model of it. We prove
IL, not machine code: the JIT and the .NET runtime are trusted.

## Layout

One Lake project, one LeanCIL pin and one `gates.json` for every target.

- Target folders mirror the C# namespace as Lean module paths: proofs about
  `Nethermind.Core.Crypto.KeccakHash` live under `Nethermind/Core/Crypto/Keccak/`, with modules
  named to match (`Nethermind.Core.Crypto.Keccak.Round`). Each target has its own README covering
  what is proved, its cost and its limits.
- Gate proofs sit in a target's `Gates/` folder. They import the extracted program, so
  `leancil gates` checks them and `lake build` does not.
- A gate proof split into modules keeps them in a folder named after the gate, listed in the
  `GateSupport` library of `lakefile.toml` (not a default target, for the same reason).
- External specifications are vendored verbatim under `Specs/<Source>/`, with their licences beside
  them.
- `artifacts/gates/<gate>` is LeanCIL's output, keyed by gate name.

## Verified targets

| Target | C# | README |
| --- | --- | --- |
| Keccak | `Nethermind.Core.Crypto.KeccakHash` | [Nethermind/Core/Crypto/Keccak](Nethermind/Core/Crypto/Keccak/README.md) |
| BLAKE2f | `Nethermind.Crypto.Blake2Compression` | [Nethermind/Crypto/Blake2](Nethermind/Crypto/Blake2/README.md) |

## Pins

- LeanCIL `0877aa426c67e7fc37b06ca3117f811c1d288536` (Lean 4.35.0, .NET SDK 11.0.100), the head of
  [LeanCIL#765](https://github.com/NethermindEth/LeanCIL/pull/765), which the BLAKE2f gate needs. It is
  a pull request commit and moves to LeanCIL's main branch once #765 merges.

## Run

Install elan, .NET SDK 11.0.100 and the `leancil` tool built from the pinned revision.

```bash
dotnet build src/Nethermind/Nethermind.Core/Nethermind.Core.csproj -c release
dotnet build src/Nethermind/Nethermind.Crypto/Nethermind.Crypto.csproj -c release

cd verification
lake build
leancil gates gates.json
```

`leancil gates` extracts each gate's method from the Release assembly, checks the proof in a clean
package and audits its axioms. A cold run first builds LeanCIL's certified library (about 7
minutes).

CI runs the gates in [verification-gates.yml](../.github/workflows/verification-gates.yml) on pull
requests and master pushes that touch a gate input, and weekly on master; extend its path filter when
adding a target.
