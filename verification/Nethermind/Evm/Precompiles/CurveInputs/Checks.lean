-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Hex
import Nethermind.Evm.Precompiles.CurveInputs.Bn254
import Nethermind.Evm.Precompiles.CurveInputs.PointEvaluation
import Nethermind.Evm.Precompiles.CurveInputs.P256Verify

/-!
# Running the transcriptions on hex vectors

`Vectors.lean` checks the transcriptions with these functions, the native code replaced by the
reference models that meet its contract (`referenceMcl`, `referenceArithmetic`, `referenceNative`,
`referenceSsl`). An output is hex behind `0x`, or `fail` for a failure. Malformed hex reads as no
bytes; `Vectors.py` writes only well-formed hex.
-/

namespace CurveInputsProof.Vectors
open EthLib.Base

/-- The bytes of hex digits with no `0x` marker. -/
def bytesOf (hex : String) : List UInt8 :=
  match hexBytes? hex.toList with
  | some bytes => bytes.toList
  | none => []

/-- An output as the vectors write it. -/
def outcome : Option (List UInt8) → String
  | some bytes => hexString bytes
  | none => "fail"

/-- ECADD gives `expected`, and when it succeeds the C#'s price is `gas`. -/
def addAgrees (eip1108 : Bool) (input : String) (gas : Nat) (expected : String) : Bool :=
  outcome (Bn254Proof.add Bn254Proof.referenceMcl Bn254Proof.referenceArithmetic (bytesOf input)) == expected &&
    (expected == "fail" || Bn254Proof.addGas eip1108 == gas)

/-- ECMUL gives `expected`, and when it succeeds the C#'s price is `gas`. -/
def mulAgrees (eip1108 : Bool) (input : String) (gas : Nat) (expected : String) : Bool :=
  outcome (Bn254Proof.mul Bn254Proof.referenceMcl Bn254Proof.referenceArithmetic (bytesOf input)) == expected &&
    (expected == "fail" || Bn254Proof.mulGas eip1108 == gas)

/-- A pairing check on `input`: a length the C# rejects fails; empty call data gives 1; when it
    succeeds the C#'s price is `gas`. The pairing itself is native and not run here. -/
def pairingAgrees (eip1108 : Bool) (input : String) (gas : Nat) (expected : String) : Bool :=
  let length := (bytesOf input).length
  (Bn254Proof.pairingLengthValid length || expected == "fail") &&
    (length != 0 || expected == hexString Bn254Proof.pairingTrue) &&
    (expected == "fail" ||
      (Bn254Proof.pairingBaseGas eip1108 + Bn254Proof.pairingDataGas eip1108 length == gas &&
        (expected == hexString Bn254Proof.pairingTrue || expected == hexString Bn254Proof.pairingFalse)))

/-- Point evaluation on `input`: the versioned hash `TryComputeCommitmentHashV1` composes matches
    the call's exactly when `hashMatches`, and `IsCanonicalFieldElement` holds of `z` and `y`
    exactly when `zCanonical` and `yCanonical` (all three computed outside Lean); `RunInternal`,
    with blst's verdict on the points given as `accepted`, gives `expected`, and when it succeeds
    the C#'s price is `gas`. -/
def pointEvaluationAgrees (input : String) (gas : Nat) (expected : String)
    (hashMatches zCanonical yCanonical accepted : Bool) : Bool :=
  let bytes := bytesOf input
  let native : PointEvaluationProof.Native :=
    { PointEvaluationProof.referenceNative with verifyPoints := fun _ _ _ _ => accepted }
  outcome (PointEvaluationProof.run native bytes) == expected &&
    (expected == "fail" || (pointEvaluationGas : Nat) == gas) &&
    (bytes.length != 192 ||
      (PointEvaluationProof.versionedHash native (slice bytes 96 48) == slice bytes 0 32) == hashMatches &&
        PointEvaluationProof.isCanonical (slice bytes 32 32) == zCanonical &&
        PointEvaluationProof.isCanonical (slice bytes 64 32) == yCanonical)

/-- P256VERIFY gives `expected`, and costs `gas`. -/
def p256Agrees (input : String) (gas : Nat) (expected : String) : Bool :=
  hexString (P256VerifyProof.run P256VerifyProof.referenceSsl (bytesOf input)) == expected &&
    P256VerifyProof.gas true == gas

end CurveInputsProof.Vectors
