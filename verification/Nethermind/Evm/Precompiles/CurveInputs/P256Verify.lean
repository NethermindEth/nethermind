-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Execution.Evm.Precompiles.P256Verify
import Nethermind.Evm.Precompiles.CurveInputs.Bytes

/-!
# P256VERIFY: input handling and gas

Transcriptions of the managed code of `SecP256r1Precompile` and of
`Nethermind.Crypto.SecP256r1.VerifySignature` (EIP-7951), proved equal to EthLib's
`Execution/Evm/Precompiles/P256Verify`. BoringSSL, which checks `r` and `s`, the range of the public
key, that it is on the curve, and the signature, is an assumed contract (`BoringSsl.Valid`).
-/

namespace P256VerifyProof
open EthLib.Base EthLib.Execution.Evm.Precompiles.P256Verify CurveInputsProof

/-! ## Constants -/

/-- The call data: the hash, `r`, `s`, then the public key's `x` and `y`. -/
macro "p256InputBytes" : term => `(160)

theorem p256InputBytes_eq : (p256InputBytes : Nat) = INPUT_BYTES := rfl

/-- The bytes of the hash, of `r`, of `s` and of each coordinate. -/
macro "p256WordBytes" : term => `(32)

/-- Where the signature `r ‖ s` starts in the call data. -/
macro "signatureOffset" : term => `(32)

/-- Where the public key's `x` starts in the call data. -/
macro "keyXOffset" : term => `(96)

/-- Where the public key's `y` starts in the call data. -/
macro "keyYOffset" : term => `(128)

theorem layout : (signatureOffset : Nat) = p256WordBytes ∧
    (keyXOffset : Nat) = signatureOffset + 2 * p256WordBytes ∧
    (keyYOffset : Nat) = keyXOffset + p256WordBytes ∧
    (p256InputBytes : Nat) = keyYOffset + p256WordBytes :=
  ⟨rfl, rfl, rfl, rfl⟩

/-! ## Gas -/

/-- `SecP256r1Precompile.BaseGasCost`: 6900 from EIP-7951, 3450 for RIP-7212 before it; its
    `DataGasCost` is 0. -/
def gas (eip7951 : Bool) : Nat := if eip7951 then 6900 else 3450

theorem gas_eq : gas true = GAS_P256VERIFY := rfl

/-! ## The call -/

/-- `EC_POINT_set_affine_coordinates_GFp` and `ECDSA_verify_p1363` on curve 415 (P-256), as
    `VerifySignature` calls them: the hash, the 64-byte signature `r ‖ s`, then the key's
    coordinates. -/
structure BoringSsl where
  verify : (hash signature x y : List UInt8) → Bool

/-- The contract the C# assumes of BoringSSL: on the slices `VerifySignature` passes, it accepts
    exactly the inputs that EIP-7951's checks and algorithm accept (EthLib's `isValid`). -/
def BoringSsl.Valid (ssl : BoringSsl) : Prop :=
  ∀ input : List UInt8, input.length = p256InputBytes →
    ssl.verify (slice input 0 p256WordBytes) (slice input signatureOffset (2 * p256WordBytes))
      (slice input keyXOffset p256WordBytes) (slice input keyYOffset p256WordBytes) = isValid input

/-- A model of BoringSSL that meets the contract: EthLib's `isValid` of the bytes put back
    together. -/
def referenceSsl : BoringSsl where
  verify hash signature x y := isValid (hash ++ signature ++ x ++ y)

/-- The contract is satisfiable. -/
theorem referenceSsl_valid : referenceSsl.Valid := by
  intro input length
  show isValid (_ ++ _ ++ _ ++ _) = isValid input
  congr 1
  have last : (input.drop keyYOffset).take p256WordBytes = input.drop keyYOffset :=
    List.take_of_length_le (by simp; omega)
  simp only [slice, List.drop_zero, last, List.append_assoc]
  have tail : (input.drop keyXOffset).take p256WordBytes ++ input.drop keyYOffset =
      input.drop keyXOffset := by
    rw [show input.drop keyYOffset = (input.drop keyXOffset).drop p256WordBytes by simp [List.drop_drop],
      List.take_append_drop]
  have middle : (input.drop signatureOffset).take (2 * p256WordBytes) ++ input.drop keyXOffset =
      input.drop signatureOffset := by
    rw [show input.drop keyXOffset = (input.drop signatureOffset).drop (2 * p256WordBytes) by
      simp [List.drop_drop], List.take_append_drop]
  rw [tail, middle, List.take_append_drop]

/-- `VerifySignature`: 160 bytes, or false. -/
def verifySignature (ssl : BoringSsl) (input : List UInt8) : Bool :=
  if input.length = p256InputBytes then
    ssl.verify (slice input 0 p256WordBytes) (slice input signatureOffset (2 * p256WordBytes))
      (slice input keyXOffset p256WordBytes) (slice input keyYOffset p256WordBytes)
  else false

/-- `VALID`, the output for a valid signature (`_successResult`): 1 as a 32-byte word. -/
def validOutput : List UInt8 := List.replicate 31 0 ++ [1]

theorem validOutput_eq : validOutput = VALID.data.toList := rfl

/-- `SecP256r1Precompile.Run`: `_successResult`, or empty output. It never fails. -/
def run (ssl : BoringSsl) (input : List UInt8) : List UInt8 :=
  if verifySignature ssl input then validOutput else []

/-- With the gas paid, `Run` returns EthLib's output: `VALID` for a valid signature, and empty output
    for any other input, of any length. -/
theorem run_eq {ssl : BoringSsl} (valid : ssl.Valid) (input : List UInt8) {gasLeft : Nat}
    (enough : GAS_P256VERIFY ≤ gasLeft) :
    some (run ssl input) = ((p256Verify ⟨input.toArray⟩ gasLeft).toOption).map (·.data.toList) := by
  unfold run verifySignature p256Verify
  rw [ite_eq_right (Nat.not_lt.mpr enough), size_mk]
  by_cases length : input.length = p256InputBytes
  · rw [ite_eq_left length, valid input length,
      ite_eq_right (fun differ : input.length ≠ INPUT_BYTES => differ length)]
    have bytes : (⟨input.toArray⟩ : ByteArray).data.toList = input := by simp
    rw [bytes]
    cases isValid input <;> rfl
  · rw [ite_eq_right length, ite_eq_left (show input.length ≠ INPUT_BYTES from length)]
    rfl

#print axioms gas_eq
#print axioms run_eq
#print axioms referenceSsl_valid

end P256VerifyProof
