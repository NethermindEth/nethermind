-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.Safety.InstructionMemory
import EthLib.Cryptography.Hash.Keccak

/-!
# `Bytes.AreEqual32`, as a function of the bytes

`Bytes.AreEqual32(ref a, ref b)` (`Nethermind.Core/Extensions/Bytes.std.cs`) reads 32 bytes at each
reference as a `Vector256<ulong>` and compares the two vectors. `ValueHash256`'s equality calls it,
so it decides whether a recomputed trie root is the expected one. The gate `AreEqual32-scalar`
proves that the compiled method computes `areEqual32`; `areEqual32_eq_one_iff` shows that this is
`1` exactly when the 32 bytes are equal.
-/

namespace BytesProof
open CIL CIL.Safety

/-- The bytes `AreEqual32` reads at each reference: one `Vector256`, the size of a
    `ValueHash256`. A macro rather than a definition, so the terms the gate tactics see keep the
    literal. -/
macro "wordBytes" : term => `(32)

/-- `wordBytes` is the length of a Keccak-256 digest, which a `ValueHash256` holds. -/
theorem wordBytes_eq : (wordBytes : Nat) = EthLib.Cryptography.Hash.Keccak.DIGEST_LEN_256 := rfl

/-- `Unsafe.ReadUnaligned<Vector256<ulong>>`: the bytes as one 256-bit value, least significant
    byte first. -/
def vectorOf (bytes : List (BitVec 8)) : BitVec 256 :=
  BitVec.ofNat 256 (byteNumber bytes)

/-- `Bytes.AreEqual32`: `1` when the two vectors are equal, `0` otherwise, as
    `Vector256.op_Equality` and a `bool` return give it. -/
def areEqual32 (a b : List (BitVec 8)) : BitVec 32 :=
  if vectorOf a == vectorOf b then 1 else 0

theorem byteNumber_cons (byte : BitVec 8) (rest : List (BitVec 8)) :
    byteNumber (byte :: rest) = byte.toNat + 256 * byteNumber rest := rfl

theorem byteNumber_lt : ∀ bytes : List (BitVec 8), byteNumber bytes < 256 ^ bytes.length
  | [] => by simp [byteNumber]
  | byte :: rest => by
    have ih : byteNumber rest + 1 ≤ 256 ^ rest.length := byteNumber_lt rest
    have hbyte : byte.toNat < 256 := byte.isLt
    have hscaled : 256 * (byteNumber rest + 1) ≤ 256 * 256 ^ rest.length :=
      Nat.mul_le_mul_left 256 ih
    rw [byteNumber_cons, List.length_cons, Nat.pow_succ]
    generalize 256 ^ rest.length = bound at hscaled ⊢
    omega

/-- Byte strings of one length that encode the same number are equal. -/
theorem byteNumber_inj : ∀ (a b : List (BitVec 8)), a.length = b.length →
    byteNumber a = byteNumber b → a = b
  | [], [], _, _ => rfl
  | [], _ :: _, hlength, _ => by simp at hlength
  | _ :: _, [], hlength, _ => by simp at hlength
  | x :: xs, y :: ys, hlength, hnumber => by
    rw [byteNumber_cons, byteNumber_cons] at hnumber
    have hx : x.toNat < 256 := x.isLt
    have hy : y.toNat < 256 := y.isLt
    have hhead : x.toNat = y.toNat := by omega
    have hrest : byteNumber xs = byteNumber ys := by omega
    rw [BitVec.eq_of_toNat_eq hhead, byteNumber_inj xs ys (by simpa using hlength) hrest]

/-- Two 32-byte strings read as vectors are equal exactly when the bytes are. -/
theorem vectorOf_inj {a b : List (BitVec 8)} (ha : a.length = wordBytes)
    (hb : b.length = wordBytes) : vectorOf a = vectorOf b ↔ a = b := by
  constructor
  · intro heq
    have hnat := congrArg BitVec.toNat heq
    simp only [vectorOf, BitVec.toNat_ofNat] at hnat
    have hbound : (256 : Nat) ^ 32 = 2 ^ 256 := rfl
    have la := byteNumber_lt a
    have lb := byteNumber_lt b
    rw [ha, hbound] at la
    rw [hb, hbound] at lb
    rw [Nat.mod_eq_of_lt la, Nat.mod_eq_of_lt lb] at hnat
    exact byteNumber_inj a b (ha.trans hb.symm) hnat
  · rintro rfl
    rfl

/-- `AreEqual32` returns `1` exactly when the 32 bytes at its two references are equal. -/
theorem areEqual32_eq_one_iff {a b : List (BitVec 8)} (ha : a.length = wordBytes)
    (hb : b.length = wordBytes) : areEqual32 a b = 1 ↔ a = b := by
  rw [← vectorOf_inj ha hb]
  unfold areEqual32
  by_cases h : vectorOf a = vectorOf b
  · rw [if_pos (by simp [h])]
    exact iff_of_true rfl h
  · rw [if_neg (by simpa using h)]
    exact iff_of_false (by decide) h

/-- Bytes of another length, so `areEqual32_eq_one_iff` needs its length hypotheses: here the
    vectors agree although the byte strings do not. -/
example : areEqual32 [0] [0, 0] = 1 := by decide

end BytesProof
