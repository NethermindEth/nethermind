-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.ScalarIntrinsics
import CIL.Safety.LoopObligations
import EthLib.Base.Proofs.ByteOrder

/-!
# Leading zeros and the bytes of a length

`RlpWriter.LengthOfLength` counts the bytes of a length as `4 - LeadingZeroCount(length) / 8`.
LeanCIL models `BitOperations.LeadingZeroCount` as `CIL.leadingZeros`; this file relates it to
`Nat.log2` and so to EthLib's `byteLength`.
-/

namespace RlpProof

open EthLib.Base.ByteOrder (byteLength byteLength_of_ne_zero)

/-- The prefix of `range' s n` on which `p` holds is `k` long when `p` holds below `s + k` and
    fails at `s + k`, with `k < n`. -/
private theorem length_takeWhile_range' (p : Nat → Bool) (s k n : Nat) (inside : k < n)
    (before : ∀ i, s ≤ i → i < s + k → p i = true) (stop : p (s + k) = false) :
    ((List.range' s n).takeWhile p).length = k := by
  induction k generalizing s n with
  | zero =>
    obtain ⟨n, rfl⟩ : ∃ m, n = m + 1 := ⟨n - 1, by omega⟩
    rw [List.range'_succ, List.takeWhile_cons, show p s = false by simpa using stop]
    rfl
  | succ k ih =>
    obtain ⟨n, rfl⟩ : ∃ m, n = m + 1 := ⟨n - 1, by omega⟩
    rw [List.range'_succ, List.takeWhile_cons, before s (Nat.le_refl s) (by omega)]
    simp only [↓reduceIte, List.length_cons]
    rw [ih (s + 1) n (by omega) (fun i low high => before i (by omega) (by omega))
      (by rw [show s + 1 + k = s + (k + 1) by omega]; exact stop)]

/-- A nonzero word has as many leading zeros as bits above its highest set bit. -/
theorem leadingZeros_eq {w : Nat} (x : BitVec w) (nonzero : x.toNat ≠ 0) :
    CIL.leadingZeros x = w - 1 - x.toNat.log2 := by
  have top : x.toNat.log2 < w := (Nat.log2_lt nonzero).2 x.isLt
  unfold CIL.leadingZeros
  rw [List.range_eq_range']
  apply length_takeWhile_range' _ 0 _ w (by omega)
  · intro i _ below
    have small : x.toNat < 2 ^ (w - 1 - i) :=
      Nat.lt_of_lt_of_le Nat.lt_log2_self (Nat.pow_le_pow_right (by decide) (by omega))
    show (!x.toNat.testBit (w - 1 - i)) = true
    rw [Nat.testBit_lt_two_pow small]
    rfl
  · show (!x.toNat.testBit (w - 1 - (0 + (w - 1 - x.toNat.log2)))) = false
    rw [show w - 1 - (0 + (w - 1 - x.toNat.log2)) = x.toNat.log2 by omega, Nat.testBit_log2 nonzero]
    rfl

/-- `4 - LeadingZeroCount(length) / 8` is the number of bytes of a positive 32-bit length. -/
theorem lengthOfLength_eq (x : BitVec 32) (nonzero : x.toNat ≠ 0) :
    4 - CIL.leadingZeros x / 8 = byteLength x.toNat := by
  have top : x.toNat.log2 < 32 := (Nat.log2_lt nonzero).2 x.isLt
  rw [leadingZeros_eq x nonzero, byteLength_of_ne_zero nonzero]
  omega

#print axioms lengthOfLength_eq

/-- A word has at most as many leading zeros as bits. -/
theorem leadingZeros_le {w : Nat} (x : BitVec w) : CIL.leadingZeros x ≤ w :=
  Nat.le_trans (List.takeWhile_sublist _).length_le (by simp)

/-- The signed `div` by 8 of a small nonnegative word is the natural-number quotient. -/
theorem divideValues_eight (n : Nat) (small : n < 2 ^ 31) :
    CIL.divideValues true false (.i32 (BitVec.ofNat 32 n)) (.i32 8#32) =
      .ok (.i32 (BitVec.ofNat 32 (n / 8))) := by
  have signed : (BitVec.ofNat 32 n).toInt = n := CIL.Safety.toInt_ofNat_of_lt (by omega)
  simp [CIL.divideValues, CIL.divideBits, signed]
  all_goals
    rw [show ((n : Int) / 8) = ((n / 8 : Nat) : Int) by omega, BitVec.ofInt_natCast]
    rfl

#print axioms divideValues_eight

end RlpProof
