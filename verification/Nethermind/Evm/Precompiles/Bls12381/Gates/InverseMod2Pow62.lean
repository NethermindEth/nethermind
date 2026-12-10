-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.StructuralLabels
import CIL.Safety.LoopScaffold

open CIL.Safety
open CIL (W32 W64)
/-! `Bls12381Affine.InverseMod2Pow62(odd)`, which computes `p^-1 mod 2^62` for the static
    constructor, returns the inverse modulo `2^62` of any odd input. -/

namespace Bls12381Proof.InverseMod2Pow62

/-- One Newton step towards `x^-1`: `y (2 - x y)`, in the wrapping arithmetic of `long`. -/
def step (x y : W64) : W64 := y * (2 - x * y)

/-- `n` Newton steps from `x`. -/
def newton (x : W64) : Nat → W64
  | 0 => x
  | n + 1 => step x (newton x n)

bind_entry entry (initial : Memory) (x : W64) (formed : initial.WellFormed) := Extracted.method0
  with [.scalar (.i64 x)] from initial allocating formed
bind_loop loop := Extracted.method0

private abbrev State (initial : Memory) (h0 h1 : Reference) :=
  FrameState [] initial [.word64, .word32] (W64 × W32)
    (fun _ => [.bytes .word64 h0, .bytes .word32 h1]) fun s => [some (.i64 s.1), some (.i32 s.2)]

bind_cutpoint header (initial : Memory) (h0 h1 : Reference) (state : State initial h0 h1) :=
  Extracted.method0 at loop.latch matching (· matches .blt _)
  with entry.frame initial h0 h1, [.scalar (.i32 5), .scalar (.i32 state.values.2)], state.memory

/-- The loop runs five Newton steps from `x` and returns the low 62 bits, changing no caller
    memory. -/
theorem run (initial : Memory) (x : W64) (formed : initial.WellFormed) :
    ∃ fuel final values, invoke Extracted.program fuel 0 [.scalar (.i64 x)] initial =
      .ok (final, values) ∧ Confined [] initial final ∧
        values = [.scalar (.i64 (newton x 5 &&& 0x3FFFFFFFFFFFFFFF#64))] := by
  obtain ⟨h0, h1, entered, enter⟩ := entry.checked initial x formed
  refine invoke_loop_satisfies Extracted.program_method0 (by cil_checked_side []) enter.setup
    (header initial h0 h1) (post := fun final values => Confined [] initial final ∧
      values = [.scalar (.i64 (newton x 5 &&& 0x3FFFFFFFFFFFFFFF#64))])
    (fun s => s.values.2.toNat ≤ 5 ∧ s.values.1 = newton x s.values.2.toNat)
    (fun s => 5 - s.values.2.toNat) (fun start => ?_) ?_
  · cil_loop_recurse start (x, 0#32)
    case invariant => simp [newton]
  rintro ⟨⟨y, i⟩, m, frame⟩ ⟨bounded, current⟩ recurse
  dsimp only at bounded current
  by_cases exit : i.toNat = 5
  · obtain rfl : i = 5#32 := BitVec.eq_of_toNat_eq exit
    have stays : ¬ (5#32).toInt < (5#32).toInt := Int.lt_irrefl _
    cil_loop_finish [stays, current]
  · have lower : i.toNat < 5 := by omega
    have lt : i.toInt < 5 := by rw [BitVec.toInt_eq_toNat_cond]; split <;> omega
    cil_loop_recurse recurse (step x y, i + 1) [lt, step]
    all_goals
      have succ : (i + 1).toNat = i.toNat + 1 := by rw [BitVec.toNat_add]; simp; omega
      simp only [succ]
    case invariant => exact ⟨by omega, by rw [current]; rfl⟩
    case measure => omega

theorem step_error (x y : W64) : 1 - x * step x y = (1 - x * y) * (1 - x * y) := by
  unfold step; grind

theorem halves (m : W64) : ∃ a, m = 2 * a ∨ m = 2 * a + 1 := by
  refine ⟨m >>> 1, ?_⟩
  rcases Nat.mod_two_eq_zero_or_one m.toNat with h | h
  · left; apply BitVec.eq_of_toNat_eq; simp [BitVec.toNat_mul, BitVec.toNat_ushiftRight]; omega
  · right; apply BitVec.eq_of_toNat_eq
    simp [BitVec.toNat_mul, BitVec.toNat_add, BitVec.toNat_ushiftRight]; omega

/-- An odd square is 1 mod 8. -/
theorem odd_square (x : W64) (odd : x.toNat % 2 = 1) : ∃ k, 1 - x * x = 8 * k := by
  obtain ⟨m, hm⟩ : ∃ m, x = 2 * m + 1 := by
    obtain ⟨m, h | h⟩ := halves x
    · subst h; simp [BitVec.toNat_mul] at odd
    · exact ⟨m, h⟩
  obtain ⟨a, h | h⟩ := halves m
  · exact ⟨-(a * (2 * a + 1)), by subst hm; subst h; grind⟩
  · exact ⟨-((2 * a + 1) * (a + 1)), by subst hm; subst h; grind⟩

/-- Five Newton steps from an odd `x`: the error `1 - x y` squares each step from a multiple of 8,
    so it reaches `8^32 = 2^96`, which is 0 mod `2^64`. -/
theorem newton_inverse (x : W64) (odd : x.toNat % 2 = 1) : x * newton x 5 = 1 := by
  obtain ⟨k, hk⟩ := odd_square x odd
  have zero : (8 : W64) ^ 32 = 0 := by decide
  have e : 1 - x * newton x 5 = (8 * k) ^ 32 := by
    simp only [newton, step_error, hk]; grind
  have : (8 * k) ^ 32 = 8 ^ 32 * k ^ 32 := by grind
  rw [this, zero] at e
  grind

/-- `InverseMod2Pow62(odd)` returns the inverse of an odd `odd` modulo `2^62`, in `[0, 2^62)`. -/
def contract : MethodContract W64 W64 where
  args x := [.scalar (.i64 x)]
  results r := [.scalar (.i64 r)]
  pre x memory := memory.WellFormed ∧ x.toNat % 2 = 1
  footprint _ := []
  post x _ _ r := r.toNat < 2 ^ 62 ∧ r.toNat * x.toNat % 2 ^ 62 = 1

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro x initial ⟨formed, odd⟩
  obtain ⟨fuel, final, values, ran, confined, rfl⟩ := run initial x formed
  refine ⟨fuel, _, ran, confined, _, rfl, ?_, ?_⟩
  · rw [BitVec.toNat_and]; exact Nat.lt_of_le_of_lt Nat.and_le_right (by decide)
  · have inverse := congrArg BitVec.toNat (newton_inverse x odd)
    rw [BitVec.toNat_mul] at inverse
    rw [BitVec.toNat_and, show (0x3FFFFFFFFFFFFFFF#64).toNat = 2 ^ 62 - 1 by decide,
      Nat.and_two_pow_sub_one_eq_mod]
    simp at inverse
    rw [Nat.mod_mul_mod, Nat.mul_comm, ← Nat.mod_mod_of_dvd _ (by decide : 2 ^ 62 ∣ 2 ^ 64),
      inverse]
#print axioms correctness

end Bls12381Proof.InverseMod2Pow62
