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
  them, or required as a pinned Lake dependency (EthLib). `Specs/EthLib.lean` imports the EthLib
  modules the proofs use; a proof that needs another one adds its import there.
- `artifacts/gates/<gate>` is LeanCIL's output, keyed by gate name.

## Verified targets

| Target | C# | README |
| --- | --- | --- |
| Keccak | `Nethermind.Core.Crypto.KeccakHash` | [Nethermind/Core/Crypto/Keccak](Nethermind/Core/Crypto/Keccak/README.md) |
| Transaction validity | `Nethermind.Core.Crypto.Signature`, `Nethermind.Evm.EvmCalculations`, `Nethermind.Evm.EthereumIntrinsicGas` | [Nethermind/Evm/TransactionValidity](Nethermind/Evm/TransactionValidity/README.md) |

## Pins

- LeanCIL `244bba01d9490a05c71732f3bd94f7793bacf60b` (Lean 4.35.0, .NET SDK 11.0.100): the `integration/nethermind-proofs` branch,
  LeanCIL main with the open LeanCIL pull requests the proofs need merged in.
- [EthLib](https://github.com/ethereum/EthLib) (CC0), a Lake dependency pinned in `lakefile.toml`
  and `lake-manifest.json` to
  [`2310d949ab9dd76a0ae4c6500843a1a6d90c4624`](https://github.com/NethermindEth/EthLib/commit/2310d949ab9dd76a0ae4c6500843a1a6d90c4624)
  on the `nethermind/lean-4.35` branch of the NethermindEth/EthLib fork: upstream
  `c30c67f837a0c6f3d042b68d432ff3afec8b9efd` plus one commit. That commit adds the `Ord ByteArray`
  instance to `EthLib/Execution/Trie/Root.lean`, which is in Lean 4.36 core but missing from
  LeanCIL's 4.35.0, and drops the Mathlib and VCVio requirements, which no module the proofs import
  uses. The fork is temporary: when LeanCIL moves to Lean 4.36, which EthLib targets, pin upstream
  EthLib directly. Lake builds only the modules `Specs/EthLib.lean` imports, with their imports.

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
minutes).

`leancil gates` audits only each gate theorem's axioms. CI also fails on any `sorry` in `lake build`
and runs `leancil audit-library` over the `Nethermind` library and the EthLib modules it builds, so a
refinement, lemma or imported EthLib proof that no gate uses must still use only `propext`,
`Quot.sound` and `Classical.choice`.

CI runs [verification-gates.yml](../.github/workflows/verification-gates.yml) on every pull request and
master push, and weekly on master. It runs `lake build` when a file under `verification/` changes, and
only the gates whose inputs changed, as `leancil gates --changed` selects them; a shared input (the
LeanCIL or EthLib pin, the toolchain, a spec, the workflow) runs everything. A `lakefile.toml` or
`gates.json` change that only adds modules or gates is not shared: each added gate is selected by
name, and the added files select the gates that import them. The `Verification gates`
job passes when nothing was selected. The certified LeanCIL library is cached per pin and toolchain and
kernel-replayed before each use.
