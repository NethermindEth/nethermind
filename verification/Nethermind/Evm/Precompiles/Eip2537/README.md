# EIP-2537 precompile inputs

Proofs about the managed input handling and gas of the seven BLS12-381 precompiles of EIP-2537
(`0x0b`-`0x11`: G1ADD, G1MSM, G2ADD, G2MSM, PAIRING_CHECK, MAP_FP_TO_G1, MAP_FP2_TO_G2), against
EthLib's `Execution/Evm/Precompiles/Bls12381`, from the pinned `EthLib` dependency (imported in
`Specs/EthLib.lean`). The curve arithmetic and the curve and subgroup checks are native (blst,
through `Nethermind.Crypto.Bls`) and are an assumed contract, `Blst.Valid`, stated as a hypothesis
of each theorem.

## What is proved

No method extracts (see Blockers), so nothing here is gated. Each method is transcribed into Lean
and the transcription is proved of EthLib. A transcription is checked by reading it against the C#
and by the vectors, not by LeanCIL; CI does not run `Vectors.cs`, so a change to one of these methods
needs `dotnet run Vectors.cs` and a reread by hand. The transcriptions follow the `std` build
(`std/` partials, `Eip2537.std.cs`); the zkEVM guests compile other bodies (the `zkevm/` partials),
which are not covered.

| C# | Transcription |
| --- | --- |
| `Bls12381*Precompile` (`BaseGasCost`, `DataGasCost`, `ValidateInputLength`); `Eip2537` (`DiscountForG1`, `DiscountForG2`, `_discountTable`) | `Gas.lean` |
| `Eip2537` (`ValidRawFp`, `ValidateRawPoint`, `TryDecodeRaw`, `DecodeAndCheckSubgroupG1`/`G2`, `_baseFieldOrder`) | `Encoding.lean` |

- `discountForG1_eq`, `discountForG2_eq`: the C# discount table and its maximum are EthLib's
  `discountG1`/`discountG2` for every positive number of pairs; `g1MsmGas_eq`, `g2MsmGas_eq`,
  `pairingGas_eq`: the MSM and pairing prices are EthLib's for every input length; the constant
  prices are EthLib's by `rfl`. `g1MsmGas_fits`, `g2MsmGas_fits`, `pairingDataGas_fits`: the `ulong`
  arithmetic on an `int` length does not wrap.
- The `*LengthValid_iff` lemmas: the length rules are EthLib's.
- `validRawFp_spec`: `ValidRawFp` accepts a 64-byte field element exactly when EthLib reads one (16
  zero bytes, then a value below `p`), and fails with the error EthLib reports.
- `decodeG1_eq`, `decodeG2_eq`: on 128 and 256 bytes, the C# decoder, with or without its subgroup
  check, succeeds exactly when EthLib's `unpadG1`/`unpadG2` and `bytesToG1`/`bytesToG2` do, and
  yields the same point; all-zero values are the point at infinity.

## Assumptions

- `Blst.Valid`: what blst computes on the inputs the C# passes it. `referenceBlst_valid` shows the
  contract is satisfiable, by EthLib's own functions.
- `EthLibLemmas`: four lemmas EthLib proves only in modules that need Mathlib, which the pinned build
  leaves out, and `pairingCheck #[] = true`, which `Checks.lean` evaluates.
