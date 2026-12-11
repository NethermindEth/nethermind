import Nethermind.Evm.Precompiles.ModExp.Model
import EthLib.Execution.Evm.Precompiles.Modexp.Core

/-!
# The ModExp model against EthLib

Relates the word-level functions of `Model.lean` to EthLib's `Modexp` spec.
-/

namespace ModExpProof

open EthLib.Base (Fork)
open EthLib.Execution.Evm.Precompiles.Modexp

theorem max_toNat (a b : BitVec 32) :
    (if b < a then a else b).toNat = max a.toNat b.toNat := by
  split <;> rename_i h <;> simp [BitVec.lt_def] at h <;> omega

/-- From Berlin, `MultComplexity` with the flag set from Fusaka is EthLib's `complexity`: no
    `ulong` operation wraps for lengths below 2^32. -/
theorem complexity_eq (fork : Fork) (berlin : Fork.berlin ≤ fork) (a b : BitVec 32) :
    (multComplexity a b (decide (Fork.fusaka ≤ fork))).toNat = complexity fork a.toNat b.toNat := by
  have hm := max_toNat a b
  have ha := a.isLt
  have hb := b.isLt
  generalize hmax : (if b < a then a else b) = m at hm
  have hlt : m.toNat < 2 ^ 32 := m.isLt
  have words : ((m.setWidth 64 + 7) >>> 3).toNat = (max a.toNat b.toNat + 7) / 8 := by
    simp [BitVec.toNat_ushiftRight, BitVec.toNat_add, BitVec.toNat_setWidth, Nat.shiftRight_eq_div_pow]
    omega
  have square : ((m.setWidth 64 + 7) >>> 3 * ((m.setWidth 64 + 7) >>> 3)).toNat =
      ((max a.toNat b.toNat + 7) / 8) ^ 2 := by
    rw [BitVec.toNat_mul, words, Nat.pow_two, Nat.mod_eq_of_lt]
    have : (max a.toNat b.toNat + 7) / 8 < 2 ^ 30 := by omega
    calc _ < 2 ^ 30 * 2 ^ 30 := Nat.mul_lt_mul'' this this
      _ ≤ 2 ^ 64 := by decide
  unfold multComplexity complexity
  simp only [hmax, WORD_BYTES, SMALL_LENGTH_BYTES, MIN_COMPLEXITY,
    show max a.toNat b.toNat + 8 - 1 = max a.toNat b.toNat + 7 by omega]
  have h32 : (32 : BitVec 32).toNat = 32 := rfl
  have h16 : (16 : BitVec 64).toNat = 16 := rfl
  by_cases f : Fork.fusaka ≤ fork
  · simp only [f, decide_true, ite_true]
    split <;> rename_i big <;> simp only [BitVec.lt_def, hm, h32] at big
    · simp only [gt_iff_lt, big, ite_true]
      have : (max a.toNat b.toNat + 7) / 8 < 2 ^ 30 := by omega
      have := Nat.mul_lt_mul'' this this
      rw [BitVec.toNat_shiftLeft, square, Nat.shiftLeft_eq, Nat.mod_eq_of_lt] <;>
        simp only [Nat.pow_two] at * <;> omega
    · simp only [gt_iff_lt, big, ite_false, h16]
  · simp only [f, decide_false, Bool.false_eq_true, ite_false, berlin, ite_true]
    exact square

#print axioms complexity_eq

-- `Fork.berlin ≤ fork` holds for every fork from Berlin on; the gas before Berlin is outside it.
example : Fork.berlin ≤ Fork.glamsterdam := by decide
-- The two sides agree on concrete lengths, with and without the EIP-7883 flag.
#guard (multComplexity 64 32 false).toNat == complexity .berlin 64 32
#guard (multComplexity 33 0 true).toNat == complexity .fusaka 33 0

end ModExpProof
