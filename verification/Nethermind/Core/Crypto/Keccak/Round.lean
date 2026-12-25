-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Specs.LeanVm.Keccak

/-! leanVM's Keccak-f[1600] round over 64-bit vectors, in the lane order and expression shape of
    `KeccakHash.AbsorbBlocksScalar`: θ's column parities and mixes, then each output plane's five
    ρ-π lanes through χ, with ι on lane 0. The lane-by-lane proof follows leanVM's
    `round_eq_roundLanes` (`formal/Statement/Fast/Keccak.lean`). -/

namespace KeccakProof.Round
open LeanVM.Parameters LeanVM.Semantics

abbrev Lanes := Vector (BitVec 64) 25

/-- `Keccak.rot` is a bit-vector rotation for every in-range offset. -/
theorem rot_toBitVec (x : UInt64) (n : Nat) (h : n < 64) :
    (Keccak.rot x n).toBitVec = x.toBitVec.rotateLeft n := by
  unfold Keccak.rot
  split
  · subst_vars; simp [BitVec.rotateLeft_def, BitVec.ushiftRight_eq_zero]
  · have left : (UInt64.ofNat n).toNat % BitVec.toNat (64 : BitVec 64) = n := by
      simp [UInt64.toNat_ofNat']; omega
    have right : (UInt64.ofNat (64 - n)).toNat % BitVec.toNat (64 : BitVec 64) = 64 - n := by
      simp [UInt64.toNat_ofNat']; omega
    rw [BitVec.rotateLeft_def, Nat.mod_eq_of_lt h]
    simp only [UInt64.toBitVec_or, UInt64.toBitVec_shiftLeft, UInt64.toBitVec_shiftRight,
      BitVec.shiftLeft_eq', BitVec.ushiftRight_eq', BitVec.toNat_umod, UInt64.toNat_toBitVec,
      Nat.toUInt64, left, right]
#print axioms rot_toBitVec

theorem rot_zero (x : UInt64) : Keccak.rot x 0 = x := by simp [Keccak.rot]

/-- One round as `AbsorbBlocksScalar` computes it. -/
def round (a : Lanes) (rc : BitVec 64) : Lanes :=
  let c0 := a[0] ^^^ a[5] ^^^ a[10] ^^^ a[15] ^^^ a[20]
  let c1 := a[1] ^^^ a[6] ^^^ a[11] ^^^ a[16] ^^^ a[21]
  let c2 := a[2] ^^^ a[7] ^^^ a[12] ^^^ a[17] ^^^ a[22]
  let c3 := a[3] ^^^ a[8] ^^^ a[13] ^^^ a[18] ^^^ a[23]
  let c4 := a[4] ^^^ a[9] ^^^ a[14] ^^^ a[19] ^^^ a[24]
  let d0 := c4 ^^^ c1.rotateLeft 1
  let d1 := c0 ^^^ c2.rotateLeft 1
  let d2 := c1 ^^^ c3.rotateLeft 1
  let d3 := c2 ^^^ c4.rotateLeft 1
  let d4 := c3 ^^^ c0.rotateLeft 1
  let b0 := a[0] ^^^ d0
  let b1 := (a[6] ^^^ d1).rotateLeft 44
  let b2 := (a[12] ^^^ d2).rotateLeft 43
  let b3 := (a[18] ^^^ d3).rotateLeft 21
  let b4 := (a[24] ^^^ d4).rotateLeft 14
  let b5 := (a[3] ^^^ d3).rotateLeft 28
  let b6 := (a[9] ^^^ d4).rotateLeft 20
  let b7 := (a[10] ^^^ d0).rotateLeft 3
  let b8 := (a[16] ^^^ d1).rotateLeft 45
  let b9 := (a[22] ^^^ d2).rotateLeft 61
  let b10 := (a[1] ^^^ d1).rotateLeft 1
  let b11 := (a[7] ^^^ d2).rotateLeft 6
  let b12 := (a[13] ^^^ d3).rotateLeft 25
  let b13 := (a[19] ^^^ d4).rotateLeft 8
  let b14 := (a[20] ^^^ d0).rotateLeft 18
  let b15 := (a[4] ^^^ d4).rotateLeft 27
  let b16 := (a[5] ^^^ d0).rotateLeft 36
  let b17 := (a[11] ^^^ d1).rotateLeft 10
  let b18 := (a[17] ^^^ d2).rotateLeft 15
  let b19 := (a[23] ^^^ d3).rotateLeft 56
  let b20 := (a[2] ^^^ d2).rotateLeft 62
  let b21 := (a[8] ^^^ d3).rotateLeft 55
  let b22 := (a[14] ^^^ d4).rotateLeft 39
  let b23 := (a[15] ^^^ d0).rotateLeft 41
  let b24 := (a[21] ^^^ d1).rotateLeft 2
  #v[b0 ^^^ (~~~b1 &&& b2) ^^^ rc, b1 ^^^ (~~~b2 &&& b3), b2 ^^^ (~~~b3 &&& b4),
    b3 ^^^ (~~~b4 &&& b0), b4 ^^^ (~~~b0 &&& b1),
    b5 ^^^ (~~~b6 &&& b7), b6 ^^^ (~~~b7 &&& b8), b7 ^^^ (~~~b8 &&& b9),
    b8 ^^^ (~~~b9 &&& b5), b9 ^^^ (~~~b5 &&& b6),
    b10 ^^^ (~~~b11 &&& b12), b11 ^^^ (~~~b12 &&& b13), b12 ^^^ (~~~b13 &&& b14),
    b13 ^^^ (~~~b14 &&& b10), b14 ^^^ (~~~b10 &&& b11),
    b15 ^^^ (~~~b16 &&& b17), b16 ^^^ (~~~b17 &&& b18), b17 ^^^ (~~~b18 &&& b19),
    b18 ^^^ (~~~b19 &&& b15), b19 ^^^ (~~~b15 &&& b16),
    b20 ^^^ (~~~b21 &&& b22), b21 ^^^ (~~~b22 &&& b23), b22 ^^^ (~~~b23 &&& b24),
    b23 ^^^ (~~~b24 &&& b20), b24 ^^^ (~~~b20 &&& b21)]

/-- Position `p` after writes `g i` at `π i` for each `i` of `l` in turn: the last write there, or
what was there. -/
private theorem getElem_foldl_setIfInBounds {α : Type} {n : Nat}
    (π : Nat → Nat) (g : Nat → α) :
    ∀ (l : List Nat) (b : Vector α n) (p : Nat) (hp : p < n),
      (l.foldl (fun b i ↦ b.setIfInBounds (π i) (g i)) b)[p] =
        ((l.reverse.find? (π · = p)).map g).getD b[p]
  | [], b, p, hp => by simp
  | i :: l, b, p, hp => by
    rw [List.foldl_cons, getElem_foldl_setIfInBounds π g l _ p hp, List.reverse_cons,
      List.find?_append]
    cases h : l.reverse.find? (π · = p) with
    | none => by_cases hi : π i = p <;> simp [hi]
    | some k => simp

/-- The lane ρ and π move to position `p`: `keccakPi (rhoPiSrc[p]) = p`. -/
private def rhoPiSrc : List Nat :=
  [0, 6, 12, 18, 24, 3, 9, 10, 16, 22, 1, 7, 13, 19, 20, 4, 5, 11, 17, 23, 2, 8, 14, 15, 21]

private theorem find_keccakPi : ∀ p < 25,
    (List.range 25).reverse.find? (keccakPi · = p) = some (rhoPiSrc.getD p 0) := by decide

/-- leanVM's round, read as 64-bit vectors, is `round`. -/
theorem round_toBitVec (a : KeccakState) (rc : UInt64) :
    (Keccak.round a rc).map UInt64.toBitVec = round (a.map UInt64.toBitVec) rc.toBitVec := by
  apply Vector.ext
  intro j hj
  simp only [Vector.getElem_map, Keccak.round, Keccak.linear]
  match j, hj with
  | n + 25, h => exact absurd h (by omega)
  | 0, _ | 1, _ | 2, _ | 3, _ | 4, _ | 5, _ | 6, _ | 7, _ | 8, _ | 9, _ | 10, _ | 11, _ | 12, _
  | 13, _ | 14, _ | 15, _ | 16, _ | 17, _ | 18, _ | 19, _ | 20, _ | 21, _ | 22, _ | 23, _ | 24, _ =>
    simp only [Keccak.lane, Array.getD_eq_getD_getElem?, Vector.size_toArray,
      Fin.is_lt, getElem?_pos, Vector.getElem_toArray, Option.getD_some, Vector.getElem?_toArray,
      Vector.toArray_ofFn, keccakRho, List.getD_eq_getElem?_getD,
      getElem_foldl_setIfInBounds, find_keccakPi, rhoPiSrc, List.length_cons, List.length_nil,
      Nat.zero_add, Nat.reduceAdd, Option.map_some, Vector.getElem_replicate, Array.size_ofFn,
      Array.getElem_ofFn, List.getElem_cons_zero, Nat.mod_succ, Nat.lt_add_one,
      Nat.reduceLT, Nat.one_mod, Nat.zero_mod, Nat.sub_self, List.getElem_cons_succ,
      Nat.reduceMod, Vector.getElem_setIfInBounds_self, round, Vector.getElem_mk,
      List.getElem_toArray, ne_eq, Nat.zero_ne_one, not_false_eq_true,
      Vector.getElem_setIfInBounds_ne, Vector.getElem_ofFn, Nat.reduceEqDiff, Nat.mod_self,
      Nat.add_zero, Nat.sub_zero, Nat.add_one_sub_one, Nat.reduceSub, Vector.getElem_map,
      UInt64.toBitVec_xor, UInt64.toBitVec_and, UInt64.toBitVec_not, rot_zero, rot_toBitVec,
      BitVec.xor_assoc]
#print axioms round_toBitVec

/-- The first `count` rounds of Keccak-f[1600] as `AbsorbBlocksScalar` computes them. -/
def rounds (count : Nat) (a : Lanes) : Lanes :=
  (keccakRC.take count).foldl (fun lanes rc => round lanes rc.toBitVec) a

/-- leanVM's permutation, read as 64-bit vectors, is all 24 rounds. -/
theorem keccakF1600_toBitVec (a : KeccakState) :
    (keccakF1600 a).map UInt64.toBitVec = rounds 24 (a.map UInt64.toBitVec) := by
  unfold keccakF1600 rounds
  rw [show keccakRC.take 24 = keccakRC from rfl]
  generalize keccakRC = constants
  induction constants generalizing a with
  | nil => rfl
  | cons rc rest ih => simp only [List.foldl_cons, ← round_toBitVec, ih]
#print axioms keccakF1600_toBitVec

/-- leanVM's `keccakF1600` of the all-zero state, and of that output, from the Keccak team's
    known-answer file `KeccakF-1600-IntermediateValues.txt`. -/
def zeroOnce : List UInt64 := [
  0xF1258F7940E1DDE7, 0x84D5CCF933C0478A, 0xD598261EA65AA9EE, 0xBD1547306F80494D,
  0x8B284E056253D057, 0xFF97A42D7F8E6FD4, 0x90FEE5A0A44647C4, 0x8C5BDA0CD6192E76,
  0xAD30A6F71B19059C, 0x30935AB7D08FFC64, 0xEB5AA93F2317D635, 0xA9A6E6260D712103,
  0x81A57C16DBCF555F, 0x43B831CD0347C826, 0x01F22F1A11A5569F, 0x05E5635A21D9AE61,
  0x64BEFEF28CC970F2, 0x613670957BC46611, 0xB87C5A554FD00ECB, 0x8C3EE88A1CCF32C8,
  0x940C7922AE3A2614, 0x1841F924A2C509E4, 0x16F53526E70465C2, 0x75F644E97F30A13B,
  0xEAF1FF7B5CECA249]

def zeroTwice : List UInt64 := [
  0x2D5C954DF96ECB3C, 0x6A332CD07057B56D, 0x093D8D1270D76B6C, 0x8A20D9B25569D094,
  0x4F9C4F99E5E7F156, 0xF957B9A2DA65FB38, 0x85773DAE1275AF0D, 0xFAF4F247C3D810F7,
  0x1F1B9EE6F79A8759, 0xE4FECC0FEE98B425, 0x68CE61B6B9CE68A1, 0xDEEA66C4BA8F974F,
  0x33C43D836EAFB1F5, 0xE00654042719DBD9, 0x7CF8A9F009831265, 0xFD5449A6BF174743,
  0x97DDAD33D8994B40, 0x48EAD5FC5D0BE774, 0xE3B8C8EE55B7B03C, 0x91A0226E649E42E9,
  0x900E3129E7BADD7B, 0x202A9EC5FAA3CCE8, 0x5B3402464E1C3DB6, 0x609F4E62A44C1059,
  0x20D06CD26A8FBF5C]

#guard (keccakF1600 (Vector.replicate 25 0)).toList == zeroOnce
#guard (keccakF1600 (keccakF1600 (Vector.replicate 25 0))).toList == zeroTwice

/-! Negative controls: the same check fails with one bit of the expected output flipped, and with
    the last round constant altered in the spec. -/
#guard (keccakF1600 (Vector.replicate 25 0)).toList != zeroOnce.set 24 (zeroOnce[24]! ^^^ 1)
#guard ((keccakRC.set 23 0).foldl Keccak.round (Vector.replicate 25 0)).toList != zeroOnce

/-- Two more rounds: the pair one iteration of the scalar loop computes. -/
theorem rounds_add_two (count : Nat) (a : Lanes) (bound : count + 2 ≤ 24) :
    rounds (count + 2) a = round (round (rounds count a) (keccakRC.getD count 0).toBitVec)
      (keccakRC.getD (count + 1) 0).toBitVec := by
  have length : keccakRC.length = 24 := rfl
  have pair : (keccakRC.drop count).take 2 =
      [keccakRC.getD count 0, keccakRC.getD (count + 1) 0] := by
    rw [List.drop_eq_getElem_cons (by omega), List.drop_eq_getElem_cons (by omega),
      List.getD_eq_getElem?_getD, List.getD_eq_getElem?_getD, List.getElem?_eq_getElem (by omega),
      List.getElem?_eq_getElem (by omega)]
    rfl
  unfold rounds
  rw [List.take_add, List.foldl_append, pair]
  rfl
#print axioms rounds_add_two

end KeccakProof.Round
