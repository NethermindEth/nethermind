import Nethermind.Evm.GasPolicy.Model
/-! Wrapping `long` and `ulong` arithmetic that does not wrap, as integer arithmetic. -/

namespace GasPolicyProof

theorem toInt_add {a b : BitVec 64} (lo : -2 ^ 63 ≤ a.toInt + b.toInt)
    (hi : a.toInt + b.toInt < 2 ^ 63) : (a + b).toInt = a.toInt + b.toInt :=
  BitVec.toInt_add_of_not_saddOverflow (by simp [BitVec.saddOverflow]; omega)

theorem toInt_sub {a b : BitVec 64} (lo : -2 ^ 63 ≤ a.toInt - b.toInt)
    (hi : a.toInt - b.toInt < 2 ^ 63) : (a - b).toInt = a.toInt - b.toInt :=
  BitVec.toInt_sub_of_not_ssubOverflow (by simp [BitVec.ssubOverflow]; omega)

theorem toInt_ofInt {i : Int} (lo : -2 ^ 63 ≤ i) (hi : i < 2 ^ 63) :
    (BitVec.ofInt 64 i).toInt = i := by
  rw [BitVec.toInt_ofInt, Int.bmod_def]
  split <;> omega

/-- A word that is a nonnegative `long` has that value as a `ulong`. -/
theorem toNat_of_nonneg {x : BitVec 64} (h : 0 ≤ x.toInt) : (x.toNat : Int) = x.toInt := by
  have := x.isLt
  rw [BitVec.toInt_eq_toNat_cond] at h ⊢
  by_cases c : 2 * x.toNat < 2 ^ 64
  · simp [c]
  · simp [c] at h; omega

theorem toInt_bounds (x : BitVec 64) : -2 ^ 63 ≤ x.toInt ∧ x.toInt < 2 ^ 63 :=
  ⟨by have := BitVec.le_toInt x; simpa using this, by have := @BitVec.toInt_lt 64 x; simpa using this⟩

theorem eq_of_toInt {a b : BitVec 64} (h : a.toInt = b.toInt) : a = b := BitVec.toInt_inj.mp h

end GasPolicyProof

namespace GasPolicyProof

theorem smin_toInt (a b : BitVec 64) : (smin a b).toInt = min a.toInt b.toInt := by
  have := toInt_bounds a; have := toInt_bounds b
  unfold smin; rw [toInt_ofInt (by omega) (by omega)]

theorem smax_toInt (a b : BitVec 64) : (smax a b).toInt = max a.toInt b.toInt := by
  have := toInt_bounds a; have := toInt_bounds b
  unfold smax; rw [toInt_ofInt (by omega) (by omega)]

end GasPolicyProof
