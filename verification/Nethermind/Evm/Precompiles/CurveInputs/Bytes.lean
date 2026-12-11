-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Proofs.Bytes
import EthLib.Base.Proofs.ByteOrder
import EthLib.Execution.Proofs.Evm.Machine.Memory

/-!
# Call data, as the curve precompiles slice it

The span operations the BN254, point evaluation and P256VERIFY precompiles apply to their call data
before they hand it to native code, as functions on byte lists, related to EthLib's `bufferRead`,
`readBytes` and big-endian numbers.
-/

namespace CurveInputsProof
open EthLib.Base EthLib.Execution.Evm

/-- `input[offset..(offset + length)]`: the slice a precompile takes once its length is checked. -/
def slice (input : List UInt8) (offset length : Nat) : List UInt8 :=
  (input.drop offset).take length

/-- The call data a fixed-length BN254 precompile reads: the first `length` bytes, or, when there are
    fewer, the call data copied into a zeroed buffer of `length` bytes (`RunPaddedInput`). -/
def fixedInput (input : List UInt8) (length : Nat) : List UInt8 :=
  if length ≤ input.length then input.take length
  else (List.range length).map fun i => input.getD i 0

/-- The bytes of a byte array built from a list. -/
theorem size_mk (input : List UInt8) : (⟨input.toArray⟩ : ByteArray).size = input.length := by
  show input.toArray.size = input.length
  simp

/-- `fixedInput` is EthLib's read of the call data, which pads with zeros past its end. -/
theorem fixedInput_eq (input : List UInt8) (length : Nat) :
    fixedInput input length = bufferRead ⟨input.toArray⟩ 0 length := by
  unfold fixedInput
  split
  · rename_i fits
    rw [bufferRead_of_le (bytes := input) (start := 0) (size := length) (by omega)]
    simp
  · simp only [bufferRead_eq, byteAtOrZero_mk, Nat.zero_add]

/-- `fixedInput` has the length the precompile reads. -/
theorem length_fixedInput (input : List UInt8) (length : Nat) :
    (fixedInput input length).length = length := by
  rw [fixedInput_eq, bufferRead_length]

/-- A slice inside the call data is EthLib's read of it. -/
theorem slice_eq_bufferRead {input : List UInt8} {offset length : Nat}
    (inside : offset + length ≤ input.length) :
    slice input offset length = bufferRead ⟨input.toArray⟩ offset length :=
  (bufferRead_of_le inside).symm

/-- A slice inside the call data holds the bytes EthLib's `readBytes` reads. -/
theorem slice_eq_readBytes {input : List UInt8} {offset length : Nat}
    (inside : offset + length ≤ (⟨input.toArray⟩ : ByteArray).size) :
    slice input offset length = (readBytes ⟨input.toArray⟩ offset length inside).toList := by
  have fits : offset + length ≤ input.length := by rw [← size_mk]; exact inside
  apply List.ext_getElem
  · simp [slice]
    omega
  · intro i _ _
    simp [slice, readBytes_eq_ofFn_data]

/-- A byte is zero (`IsZero64`, `IsZero128`). -/
def isZeroByte (byte : UInt8) : Bool := byte == 0

/-- Big-endian bytes read as zero exactly when every byte is zero. -/
theorem ofBE_eq_zero_iff (bytes : List UInt8) : ByteOrder.ofBE bytes = 0 ↔ ∀ b ∈ bytes, b = 0 := by
  induction bytes with
  | nil => simp
  | cons b rest ih =>
    simp only [ByteOrder.ofBE_cons, List.forall_mem_cons]
    rw [← ih]
    have below := ByteOrder.ofBE_lt rest
    have zero : b = 0 ↔ b.toNat = 0 :=
      ⟨fun h => by subst h; rfl, fun h => UInt8.toNat_inj.mp h⟩
    rw [zero]
    constructor
    · intro sum
      have rest0 : ByteOrder.ofBE rest = 0 := by omega
      have high0 : b.toNat * 256 ^ rest.length = 0 := by omega
      rcases Nat.mul_eq_zero.mp high0 with first | power
      · exact ⟨first, rest0⟩
      · omega
    · rintro ⟨first, rest0⟩
      rw [first, rest0]
      simp

/-- `bytes.All(b => b == 0)` is the big-endian number being zero. -/
theorem all_isZeroByte_iff (bytes : List UInt8) :
    bytes.all isZeroByte = true ↔ ByteOrder.ofBE bytes = 0 := by
  rw [ofBE_eq_zero_iff]
  simp [isZeroByte]

/-- `a.SequenceCompareTo(b) < 0` on spans of one length: at the first byte where they differ, `a`'s
    is smaller. -/
def lexLt : List UInt8 → List UInt8 → Bool
  | a :: as, b :: bs => if a = b then lexLt as bs else decide (a.toNat < b.toNat)
  | _, _ => false

/-- On byte strings of one length, the lexicographic order is the order of their big-endian
    numbers. -/
theorem lexLt_iff (a b : List UInt8) (same : a.length = b.length) :
    lexLt a b = true ↔ ByteOrder.ofBE a < ByteOrder.ofBE b := by
  induction a generalizing b with
  | nil =>
    cases b with
    | nil => simp [lexLt]
    | cons _ _ => simp at same
  | cons x xs ih =>
    cases b with
    | nil => simp at same
    | cons y ys =>
      have rest : xs.length = ys.length := by simpa using same
      have tail := ih ys rest
      have hx := ByteOrder.ofBE_lt xs
      have hy := ByteOrder.ofBE_lt ys
      rw [ByteOrder.ofBE_cons, ByteOrder.ofBE_cons, ← rest]
      rw [← rest] at hy
      by_cases e : x = y
      · subst e
        have step : lexLt (x :: xs) (x :: ys) = lexLt xs ys := by simp [lexLt]
        rw [step, tail]
        constructor <;> intro h <;> omega
      · have differ : x.toNat ≠ y.toNat := fun t => e (UInt8.toNat_inj.mp t)
        have step : lexLt (x :: xs) (y :: ys) = decide (x.toNat < y.toNat) := by simp [lexLt, e]
        rw [step, decide_eq_true_eq]
        generalize 256 ^ xs.length = power at hx hy ⊢
        constructor
        · intro lt
          have scaled := Nat.mul_le_mul (show x.toNat + 1 ≤ y.toNat by omega) (Nat.le_refl power)
          rw [Nat.add_mul, Nat.one_mul] at scaled
          omega
        · intro lt
          apply Nat.lt_of_not_le
          intro ge
          have scaled := Nat.mul_le_mul (show y.toNat + 1 ≤ x.toNat by omega) (Nat.le_refl power)
          rw [Nat.add_mul, Nat.one_mul] at scaled
          omega

#print axioms lexLt_iff
#print axioms fixedInput_eq
#print axioms slice_eq_readBytes

end CurveInputsProof
