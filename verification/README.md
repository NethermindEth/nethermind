# Verification

Machine-checked proofs, with [LeanCIL](https://github.com/NethermindEth/LeanCIL), about compiled
Nethermind methods. LeanCIL extracts a method's CIL from the Release assembly into Lean and checks a
proof against its semantics, so a proof is about the code that ships, not a model of it.

## Layout

One Lake project, one LeanCIL pin and one `gates.json` for every target.

- Target folders mirror the C# namespace as Lean module paths: proofs about
  `Nethermind.Core.Crypto.KeccakHash` live under `Nethermind/Core/Crypto/Keccak/`, with modules
  named to match (`Nethermind.Core.Crypto.Keccak.Round`). Each target has its own README covering
  what is proved, its cost and its limits.
- Gate proofs sit in a target's `Gates/` folder. They import the extracted program, so
  `leancil gates` checks them and `lake build` does not.
- External specifications are vendored verbatim under `Specs/<Source>/`, with their licences beside
  them.
- `artifacts/gates/<gate>` is LeanCIL's output, keyed by gate name.

## Verified targets

| Target | C# | README |
| --- | --- | --- |
| Keccak | `Nethermind.Core.Crypto.KeccakHash` | [Nethermind/Core/Crypto/Keccak](Nethermind/Core/Crypto/Keccak/README.md) |

## Pins

- LeanCIL `b3e1a935a6339c974c0f3b318547d1da210486dd` (Lean 4.35.0, .NET SDK 11.0.100).

## Run

Install elan, .NET SDK 11.0.100 and the `leancil` tool built from the pinned revision.

```bash
dotnet build src/Nethermind/Nethermind.Core/Nethermind.Core.csproj -c release

cd verification
lake build
leancil gates gates.json
```

`leancil gates` extracts each gate's method from the Release assembly, checks the proof in a clean
package and audits its axioms. A cold run first builds LeanCIL's certified library (about 7
minutes). No CI workflow runs the gates yet.
