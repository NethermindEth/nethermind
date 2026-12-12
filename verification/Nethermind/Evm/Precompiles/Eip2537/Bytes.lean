-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Proofs.ByteOrder

/-!
# Spans, as `Eip2537` reads them

The span operations the EIP-2537 precompiles apply to their call data, as functions on byte lists,
related to EthLib's big-endian numbers.
-/

namespace Eip2537Proof
open EthLib.Base

/-- `span.ContainsAnyExcept((byte)0)`: some byte is not zero. -/
def anyNonzero (bytes : List UInt8) : Bool := bytes.any (· != 0)

/-- No byte is nonzero exactly when the span is all zeros. -/
theorem anyNonzero_eq_false_iff (bytes : List UInt8) :
    anyNonzero bytes = false ↔ bytes = List.replicate bytes.length 0 := by
  rw [List.eq_replicate_iff]
  simp [anyNonzero]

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

/-- `ContainsAnyExcept((byte)0)` fails exactly when the big-endian number is zero. -/
theorem anyNonzero_eq_false_iff_ofBE (bytes : List UInt8) :
    anyNonzero bytes = false ↔ ByteOrder.ofBE bytes = 0 := by
  rw [ofBE_eq_zero_iff]
  simp [anyNonzero]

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

/-! ## Slices of concatenations -/

section
variable {a b : List UInt8}

theorem take_append_of_length {n : Nat} (length : a.length = n) : (a ++ b).take n = a :=
  List.take_left' length

theorem drop_append_of_length {n : Nat} (length : a.length = n) : (a ++ b).drop n = b :=
  List.drop_left' length

theorem take_of_length {n : Nat} (length : a.length = n) : a.take n = a := by
  have whole := take_append_of_length (b := []) length
  simpa using whole

theorem take_append_add (n : Nat) : (a ++ b).take (a.length + n) = a ++ b.take n := by
  induction a with
  | nil => simp
  | cons x xs ih =>
    simp only [List.cons_append, List.length_cons]
    rw [Nat.add_right_comm, List.take_succ_cons, ih]

theorem drop_append_add (n : Nat) : (a ++ b).drop (a.length + n) = b.drop n := by
  induction a with
  | nil => simp
  | cons x xs ih =>
    simp only [List.cons_append, List.length_cons]
    rw [Nat.add_right_comm, List.drop_succ_cons, ih]

end

#print axioms take_append_add
#print axioms drop_append_add

#print axioms anyNonzero_eq_false_iff_ofBE
#print axioms lexLt_iff

end Eip2537Proof
