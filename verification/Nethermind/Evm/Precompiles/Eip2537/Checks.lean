-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Evm.Precompiles.Eip2537.Calls

/-!
# Evaluated facts and the vector check

`EthLibLemmas.pairingCheck_empty`, evaluated, and `agrees`, which `Vectors.lean` runs each
transcription through with `referenceBlst`.
-/

namespace Eip2537Proof
open EthLib.Cryptography.Bls (G1 G2 pairingCheck)

-- The empty product of pairings is 1.
#guard pairingCheck (#[] : Array (G1 × G2))

/-- The precompiles `Vectors.lean` checks. -/
inductive Precompile where
  | g1add
  | g1msm
  | g2add
  | g2msm

/-- The transcription of each precompile's `Run`. -/
def Precompile.run : Precompile → Blst → List UInt8 → Except Failure (List UInt8)
  | .g1add => g1Add
  | .g1msm => g1MsmCall
  | .g2add => g2Add
  | .g2msm => g2MsmCall

/-- The transcription of each precompile's `BaseGasCost` plus `DataGasCost`, on a length. -/
def Precompile.gas : Precompile → Nat → Nat
  | .g1add, _ => g1AddGas
  | .g1msm, length => g1MsmGas (length / blsG1ItemBytes)
  | .g2add, _ => g2AddGas
  | .g2msm, length => g2MsmGas (length / blsG2ItemBytes)

/-- The value of a hexadecimal digit. -/
def hexDigit (c : Char) : Nat :=
  if c.isDigit then c.toNat - '0'.toNat else c.toLower.toNat - 'a'.toNat + 10

/-- The bytes a string of hexadecimal digit pairs writes. -/
def parseHex (s : String) : List UInt8 :=
  go s.toList
where
  go : List Char → List UInt8
    | high :: low :: rest => UInt8.ofNat (16 * hexDigit high + hexDigit low) :: go rest
    | _ => []

/-- The transcription, with `referenceBlst`, returns `expected` at the price `gas`, or fails where
    `expected` is `fail`. A failure consumes all the gas, so the price is compared on success only. -/
def agrees (precompile : Precompile) (input : String) (gas : Nat) (expected : String) : Bool :=
  let data := parseHex input
  match precompile.run referenceBlst data with
  | .ok output => expected != "fail" && output == parseHex expected && precompile.gas data.length == gas
  | .error _ => expected == "fail"

end Eip2537Proof
