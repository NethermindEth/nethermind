-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL

/-! Signed 62-bit limbs, as `Bls12381Affine`'s divstep inverse holds integers below `2^384`: seven
    `long`s `d[0..6]` stand for `Σ d[i] · 2^(62 i)`, with `d[0..5]` normally in `[0, 2^62)` and the
    sign in `d[6]`. This module models `Carry` and `Negate` as list functions, states their
    contracts, and proves what the models compute. -/

namespace Bls12381Proof
open CIL.Safety
open CIL (W32 W64)

/-- `LimbMask`, `2^62 - 1`. -/
def mask : W64 := 0x3FFFFFFFFFFFFFFF#64

/-- The integer that signed 62-bit limbs stand for, the lowest limb first. -/
def signedValue (limbs : List W64) : Int :=
  limbs.foldr (fun limb rest => limb.toInt + 2 ^ 62 * rest) 0

/-- Every limb is within `2^63 - 4` of zero, so no carry or negation overflows a `long`. -/
def Bounded (limbs : List W64) : Prop :=
  ∀ limb ∈ limbs, -2 ^ 63 + 4 ≤ limb.toInt ∧ limb.toInt ≤ 2 ^ 63 - 4

/-- The six low limbs are in `[0, 2^62)`. -/
def Normalized (limbs : List W64) : Prop := ∀ i < 6, (limbs.getD i 0).toNat < 2 ^ 62

/-- Iteration `i` of `Carry`'s loop: adds limb `i` shifted right by 62 (arithmetically) to limb
    `i + 1`, then masks limb `i` to its low 62 bits. -/
def carryAt (limbs : List W64) (i : Nat) : List W64 :=
  let raised := limbs.set (i + 1) (limbs.getD (i + 1) 0 + (limbs.getD i 0).sshiftRight 62)
  raised.set i (raised.getD i 0 &&& mask)

/-- The first `k` iterations of `Carry`'s loop. -/
def carryUpTo (limbs : List W64) : Nat → List W64
  | 0 => limbs
  | k + 1 => carryAt (carryUpTo limbs k) k

/-- What `Carry` leaves in its seven limbs. -/
def carry (limbs : List W64) : List W64 := carryUpTo limbs 6

/-- The first `k` iterations of `Negate`'s loop: the first `k` limbs negated. -/
def negateUpTo (limbs : List W64) (k : Nat) : List W64 :=
  (limbs.take k).map (fun limb => -limb) ++ limbs.drop k

/-- What `Negate` leaves in its seven limbs: each limb negated, then carried. -/
def negate (limbs : List W64) : List W64 := carry (negateUpTo limbs 7)

/-- Before iteration `k` of `Negate`'s loop, limb `k` is still the input's. -/
theorem negateUpTo_at (limbs : List W64) (k : Nat) (h : k < limbs.length) :
    (negateUpTo limbs k)[k]? = some limbs[k] := by
  simp [negateUpTo, List.getElem?_append_right, Nat.min_eq_left (Nat.le_of_lt h), h]

/-- Iteration `k` of `Negate`'s loop negates limb `k`. -/
theorem negateUpTo_succ (limbs : List W64) (k : Nat) (h : k < limbs.length) :
    negateUpTo limbs (k + 1) = (negateUpTo limbs k).set k (-limbs[k]) := by
  apply List.ext_getElem?
  intro i
  simp only [negateUpTo, List.getElem?_set, List.getElem?_append, List.length_map, List.length_take,
    List.getElem?_map, List.getElem?_take, List.getElem?_drop, List.length_append, List.length_drop]
  by_cases hi : i < k
  · simp [hi, show i < k + 1 by omega, Nat.min_eq_left (by omega : k ≤ limbs.length),
      Nat.min_eq_left (by omega : k + 1 ≤ limbs.length)]
    omega
  · by_cases he : i = k
    · subst he; simp [Nat.min_eq_left (by omega : i ≤ limbs.length),
        Nat.min_eq_left (by omega : i + 1 ≤ limbs.length), h]; omega
    · simp [hi, show ¬ i < k + 1 by omega, Nat.min_eq_left (by omega : k ≤ limbs.length),
        Nat.min_eq_left (by omega : k + 1 ≤ limbs.length), Ne.symm he]
      congr 1; omega

theorem carryAt_length (limbs : List W64) (i : Nat) :
    (carryAt limbs i).length = limbs.length := by
  simp [carryAt]

theorem carryUpTo_length (limbs : List W64) (k : Nat) :
    (carryUpTo limbs k).length = limbs.length := by
  induction k with
  | zero => rfl
  | succ k ih => simp [carryUpTo, carryAt_length, ih]

/-- Masking keeps the low 62 bits, as a value in `[0, 2^62)`. -/
theorem toInt_mask (x : W64) :
    (x &&& mask).toInt = x.toInt % 2 ^ 62 ∧ (x &&& mask).toNat < 2 ^ 62 := by
  have masked : (x &&& mask).toNat = x.toNat % 2 ^ 62 := by
    rw [BitVec.toNat_and, show mask.toNat = 2 ^ 62 - 1 by decide,
      Nat.and_two_pow_sub_one_eq_mod]
  refine ⟨?_, by rw [masked]; omega⟩
  rw [BitVec.toInt_eq_toNat_bmod, masked, BitVec.toInt_eq_toNat_bmod]
  have := x.isLt
  simp only [Int.bmod_def]
  split <;> split <;> omega

/-- One carry step keeps `x + 2^62 y`, leaves `x` in `[0, 2^62)`, and keeps the new `y` within
    the bound the next step needs. -/
theorem carry_step (x y : W64) (hx : -2 ^ 63 + 2 ≤ x.toInt ∧ x.toInt ≤ 2 ^ 63 - 3)
    (hy : -2 ^ 63 + 4 ≤ y.toInt ∧ y.toInt ≤ 2 ^ 63 - 4) :
    (x &&& mask).toInt + 2 ^ 62 * (y + x.sshiftRight 62).toInt = x.toInt + 2 ^ 62 * y.toInt ∧
    (x &&& mask).toNat < 2 ^ 62 ∧
    -2 ^ 63 + 2 ≤ (y + x.sshiftRight 62).toInt ∧ (y + x.sshiftRight 62).toInt ≤ 2 ^ 63 - 3 := by
  obtain ⟨maskInt, maskNat⟩ := toInt_mask x
  have shift : (x.sshiftRight 62).toInt = x.toInt / 2 ^ 62 := by
    rw [BitVec.toInt_sshiftRight, Int.shiftRight_eq_div_pow]; rfl
  have sum : (y + x.sshiftRight 62).toInt = y.toInt + x.toInt / 2 ^ 62 := by
    rw [BitVec.toInt_add, shift, Int.bmod_def]
    split <;> omega
  refine ⟨?_, maskNat, ?_, ?_⟩ <;> rw [sum] <;> try rw [maskInt]
  all_goals omega

/-- `Carry` keeps the value of bounded limbs and normalizes the six low ones. -/
theorem carry_spec {limbs : List W64} (seven : limbs.length = 7) (bounded : Bounded limbs) :
    signedValue (carry limbs) = signedValue limbs ∧ Normalized (carry limbs) := by
  match limbs, seven with
  | [l0, l1, l2, l3, l4, l5, l6], _ =>
  simp only [Bounded, List.mem_cons, List.not_mem_nil, or_false, forall_eq_or_imp,
    forall_eq] at bounded
  obtain ⟨b0, b1, b2, b3, b4, b5, b6⟩ := bounded
  obtain ⟨e0, n0, c0⟩ := carry_step l0 l1 ⟨by omega, by omega⟩ b1
  obtain ⟨e1, n1, c1⟩ := carry_step _ l2 c0 b2
  obtain ⟨e2, n2, c2⟩ := carry_step _ l3 c1 b3
  obtain ⟨e3, n3, c3⟩ := carry_step _ l4 c2 b4
  obtain ⟨e4, n4, c4⟩ := carry_step _ l5 c3 b5
  obtain ⟨e5, n5, c5⟩ := carry_step _ l6 c4 b6
  simp only [carry, carryUpTo, carryAt, List.getD, List.set, List.getElem?_cons_zero,
    List.getElem?_cons_succ, Option.getD_some]
  refine ⟨?_, ?_⟩
  · simp only [signedValue, List.foldr]
    omega
  · intro i hi
    match i, hi with
    | 0, _ => simpa using n0
    | 1, _ => simpa using n1
    | 2, _ => simpa using n2
    | 3, _ => simpa using n3
    | 4, _ => simpa using n4
    | 5, _ => simpa using n5

/-- Negating a bounded limb negates its value and keeps it bounded. -/
theorem negate_limb (x : W64) (hx : -2 ^ 63 + 4 ≤ x.toInt ∧ x.toInt ≤ 2 ^ 63 - 4) :
    (-x).toInt = -x.toInt ∧ -2 ^ 63 + 4 ≤ (-x).toInt ∧ (-x).toInt ≤ 2 ^ 63 - 4 := by
  have negated : (-x).toInt = -x.toInt := by
    rw [BitVec.toInt_neg, Int.bmod_def]
    split <;> omega
  exact ⟨negated, by omega, by omega⟩

/-- Negating bounded limbs negates their value. -/
theorem signedValue_map_neg : ∀ {limbs : List W64}, Bounded limbs →
    signedValue (limbs.map fun limb => -limb) = -signedValue limbs
  | [], _ => by simp [signedValue]
  | limb :: rest, bounded => by
    have negated := negate_limb limb (bounded limb List.mem_cons_self)
    have tail := signedValue_map_neg (limbs := rest) fun x mem => bounded x (List.mem_cons_of_mem _ mem)
    simp only [signedValue, List.map_cons, List.foldr_cons] at tail ⊢
    rw [tail, negated.1]
    omega

/-- Negating bounded limbs keeps them bounded. -/
theorem Bounded.map_neg {limbs : List W64} (bounded : Bounded limbs) :
    Bounded (limbs.map fun limb => -limb) := by
  intro x mapped
  obtain ⟨limb, mem, rfl⟩ := List.mem_map.1 mapped
  exact (negate_limb limb (bounded limb mem)).2

/-- `Negate` negates the value of bounded limbs and normalizes the six low ones. -/
theorem negate_spec {limbs : List W64} (seven : limbs.length = 7) (bounded : Bounded limbs) :
    signedValue (negate limbs) = -signedValue limbs ∧ Normalized (negate limbs) := by
  have negated : negateUpTo limbs 7 = limbs.map fun limb => -limb := by
    simp [negateUpTo, List.take_of_length_le (Nat.le_of_eq seven),
      List.drop_of_length_le (Nat.le_of_eq seven)]
  have spec := carry_spec (by simp [seven]) bounded.map_neg
  rw [negate, negated]
  exact ⟨spec.1.trans (signedValue_map_neg bounded), spec.2⟩

/-- The byte offset `8 i` the compiled `d + i` forms for element `i` of a `long*`. -/
theorem scaled (idx : W32) (small : idx.toNat < 2 ^ 31) :
    BitVec.ofNat 64 1 * BitVec.ofInt 64 ((BitVec.signExtend 64 idx * 8#64).toInt) =
      BitVec.ofNat 64 8 * BitVec.ofNat 64 idx.toNat := by
  have extended : BitVec.signExtend 64 idx = BitVec.ofNat 64 idx.toNat := by
    have msb : idx.msb = false := by
      rw [BitVec.msb_eq_decide]; simp; omega
    rw [BitVec.signExtend_eq_setWidth_of_msb_false msb]
    apply BitVec.eq_of_toNat_eq; simp
  rw [BitVec.ofInt_toInt, extended]
  apply BitVec.eq_of_toNat_eq; simp [BitVec.toNat_mul]; omega

/-- `d + i` on a `long*` addresses element `i`, as `add_element` does for a scaled index. -/
theorem add_byte_element {m : Memory} {base : Reference} {idx : W32} {writing : Bool}
    (formed : m.WellFormed) (valid : form m base = .ok base) (small : idx.toNat < 2 ^ 31)
    (target : access m (base.element 8 idx.toNat) 8 1 writing = .ok ()) :
    add m base 1 (BitVec.ofInt 64 ((BitVec.signExtend 64 idx * 8#64).toInt)) =
      .ok (base.element 8 idx.toNat) := by
  have element := add_element formed valid target
  simp only [add] at element ⊢
  rw [scaled idx small]; exact element

/-- Seven limbs at `base`, readable and writable: what `Carry` and `Negate` take. -/
def LimbsAt (memory : Memory) (base : Reference) (limbs : List W64) : Prop :=
  memory.WellFormed ∧ form memory base = .ok base ∧ limbs.length = 7 ∧
    Contents memory base 8 limbs ∧ Writable memory base 8 0 7

/-- `Carry(long* d)`: on seven readable, writable limbs it returns, writing only those 56 bytes,
    and leaves `carry limbs`; for bounded limbs that has the same value with the six low limbs in
    `[0, 2^62)`. -/
def carryContract : MethodContract (Reference × List W64) Unit where
  args input := [.reference (.address input.1)]
  results _ := []
  pre input memory := LimbsAt memory input.1 input.2
  footprint input := [(input.1, 8 * 7)]
  post input _ final _ := Contents final input.1 8 (carry input.2) ∧
    (Bounded input.2 → signedValue (carry input.2) = signedValue input.2 ∧
      Normalized (carry input.2))

/-- `Negate(long* d)`: as `Carry`, leaving `negate limbs`; for bounded limbs that is the
    negated value with the six low limbs in `[0, 2^62)`. -/
def negateContract : MethodContract (Reference × List W64) Unit where
  args input := [.reference (.address input.1)]
  results _ := []
  pre input memory := LimbsAt memory input.1 input.2
  footprint input := [(input.1, 8 * 7)]
  post input _ final _ := Contents final input.1 8 (negate input.2) ∧
    (Bounded input.2 → signedValue (negate input.2) = -signedValue input.2 ∧
      Normalized (negate input.2))

/-! Witnesses that the hypotheses above are satisfiable. -/

/-- Seven limbs at both of `Bounded`'s edges, with positive and negative carries and a negative top
    limb. -/
def sampleLimbs : List W64 :=
  [0x7FFFFFFFFFFFFFFC#64, 0x4000000000000000#64, 3#64, 0#64, 0xFFFFFFFFFFFFFFFF#64, 1#64,
    0x8000000000000004#64]

example : Bounded sampleLimbs := by
  simp only [Bounded, sampleLimbs, List.mem_cons, List.not_mem_nil, or_false, forall_eq_or_imp,
    forall_eq, BitVec.toInt_eq_toNat_cond]
  decide

example : ¬ Bounded [0x7FFFFFFFFFFFFFFD#64, 0, 0, 0, 0, 0, 0] := fun bounded => by
  have := (bounded _ List.mem_cons_self).2
  simp [BitVec.toInt_eq_toNat_cond] at this

#guard signedValue (carry sampleLimbs) == signedValue sampleLimbs
#guard signedValue (negate sampleLimbs) == -signedValue sampleLimbs
example : Normalized (carry sampleLimbs) := by unfold Normalized; decide
example : Normalized (negate sampleLimbs) := by unfold Normalized; decide

/-- A caller buffer holding `sampleLimbs` meets `LimbsAt`, the precondition of both contracts. -/
example : LimbsAt (fixtureMemory 56 [sampleLimbs.flatMap fun limb => numberBytes limb.toNat 8])
    (fixtureRef 0) sampleLimbs := by
  refine ⟨fixtureMemory_wellFormed _ _, rfl, rfl, ?_, ?_⟩
  · intro i x h
    match i, h with
    | 0, h | 1, h | 2, h | 3, h | 4, h | 5, h | 6, h => cases h; rfl
  · intro i hi
    match i, hi with
    | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ | 6, _ => rfl

end Bls12381Proof
