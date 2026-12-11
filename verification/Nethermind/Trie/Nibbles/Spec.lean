-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Trie.Nibbles.Model
import CIL.Safety.BufferContents
import CIL.Safety.ByteRoundTrip
import EthLib.Execution.Trie.HexPrefix

/-!
# Nibble expansion against EthLib

`spread` writes, byte by byte, EthLib's `bytesToNibbleList` of the four bytes it is given
(`spread_nibbles`). `fold` undoes it (`fold_spread`), and on a word of nibbles `spread` undoes `fold`
(`spread_fold`), so `fold` gives the bytes they pack to.
-/

namespace NibblesProof
open CIL.Safety EthLib.Execution.Trie

/-! ## Bytes, bit by bit -/

/-- Bit `j` of a little-endian number is bit `j % 8` of byte `j / 8`. -/
theorem testBit_byteNumber (bytes : List (BitVec 8)) (j : Nat) :
    (byteNumber bytes).testBit j = (bytes.getD (j / 8) 0).getLsbD (j % 8) := by
  induction bytes generalizing j with
  | nil => simp [byteNumber]
  | cons byte bytes ih =>
    rw [byteNumber_cons, Nat.add_comm, show (256 : Nat) = 2 ^ 8 from rfl,
      Nat.testBit_two_pow_mul_add _ byte.isLt]
    by_cases low : j < 8
    · rw [if_pos low, Nat.div_eq_of_lt low, Nat.mod_eq_of_lt low]
      rfl
    · rw [if_neg low, ih]
      have div : j / 8 = (j - 8) / 8 + 1 := by omega
      have mod : j % 8 = (j - 8) % 8 := by omega
      rw [div, mod]
      rfl

/-! ## The nibbles of a word -/

/-- The bit where nibble `k` of a little-endian word starts: the high nibble of byte `k / 2` for an
    even `k`, its low nibble for an odd one. -/
def nibblePosition (k : Nat) : Nat := 8 * (k / 2) + 4 * (1 - k % 2)

/-- Nibble `k` of `value`, as a byte. -/
def nibbleAt (value : BitVec 32) (k : Nat) : BitVec 8 :=
  ((value >>> nibblePosition k).setWidth 4).setWidth 8

/-- The eight nibbles of `value`, one per byte, high nibble first. -/
def nibbleWord (value : BitVec 32) : List (BitVec 8) := (List.range 8).map (nibbleAt value)

theorem nibbleWord_length (value : BitVec 32) : (nibbleWord value).length = 8 := by
  simp [nibbleWord]

/-- `spread` is the little-endian number of the nibble bytes. -/
theorem spread_eq (value : BitVec 32) :
    spread value = BitVec.ofNat 64 (byteNumber (nibbleWord value)) := by
  apply BitVec.eq_of_getLsbD_eq
  intro j bound
  rw [BitVec.getLsbD_ofNat, testBit_byteNumber]
  have cases : j = 0 ∨ j = 1 ∨ j = 2 ∨ j = 3 ∨ j = 4 ∨ j = 5 ∨ j = 6 ∨ j = 7 ∨ j = 8 ∨ j = 9 ∨ j = 10 ∨ j = 11 ∨ j = 12 ∨ j = 13 ∨ j = 14 ∨ j = 15 ∨ j = 16 ∨ j = 17 ∨ j = 18 ∨ j = 19 ∨ j = 20 ∨ j = 21 ∨ j = 22 ∨ j = 23 ∨ j = 24 ∨ j = 25 ∨ j = 26 ∨ j = 27 ∨ j = 28 ∨ j = 29 ∨ j = 30 ∨ j = 31 ∨ j = 32 ∨ j = 33 ∨ j = 34 ∨ j = 35 ∨ j = 36 ∨ j = 37 ∨ j = 38 ∨ j = 39 ∨ j = 40 ∨ j = 41 ∨ j = 42 ∨ j = 43 ∨ j = 44 ∨ j = 45 ∨ j = 46 ∨ j = 47 ∨ j = 48 ∨ j = 49 ∨ j = 50 ∨ j = 51 ∨ j = 52 ∨ j = 53 ∨ j = 54 ∨ j = 55 ∨ j = 56 ∨ j = 57 ∨ j = 58 ∨ j = 59 ∨ j = 60 ∨ j = 61 ∨ j = 62 ∨ j = 63 := by omega
  rcases cases with rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl
  all_goals simp [spread, nibbleWord, nibbleAt, nibblePosition, List.getD_eq_getElem?_getD,
    List.getElem?_map, List.getElem?_range]

/-- Bytes in memory, as EthLib's bytes. -/
def toBytes (bytes : List (BitVec 8)) : ByteArray := ⟨(bytes.map UInt8.ofBitVec).toArray⟩

/-- The nibble bytes are EthLib's `bytesToNibbleList` of the word's four bytes. -/
theorem nibbleWord_eq (value : BitVec 32) :
    nibbleWord value =
      (bytesToNibbleList (toBytes (numberBytes value.toNat 4))).map fun n => BitVec.ofNat 8 n.val := by
  have unfolded : (bytesToNibbleList (toBytes (numberBytes value.toNat 4))).map
      (fun n : Nibble => BitVec.ofNat 8 n.val) =
      [0, 1, 2, 3].flatMap fun i =>
        [BitVec.ofNat 8 (highNibble (UInt8.ofBitVec (BitVec.ofNat 8 (value.toNat / 256 ^ i)))).val,
         BitVec.ofNat 8 (lowNibble (UInt8.ofBitVec (BitVec.ofNat 8 (value.toNat / 256 ^ i)))).val] :=
    rfl
  rw [unfolded]
  simp only [nibbleWord, List.flatMap_cons, List.flatMap_nil, List.cons_append, List.nil_append,
    List.append_nil, show List.range 8 = [0, 1, 2, 3, 4, 5, 6, 7] from rfl, List.map_cons,
    List.map_nil, List.cons.injEq, and_true]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;>
    (apply BitVec.eq_of_toNat_eq
     simp only [nibbleAt, nibblePosition, highNibble, lowNibble, BitVec.toNat_setWidth,
       BitVec.toNat_ushiftRight, BitVec.toNat_ofNat, UInt8.toNat_ofBitVec, Nat.shiftRight_eq_div_pow,
       Nat.reduceDiv, Nat.reduceMod, Nat.reduceMul, Nat.reduceAdd, Nat.reduceSub, Nat.reducePow,
       Nat.div_one]
     omega)

/-- The bytes `spread` writes are EthLib's `bytesToNibbleList` of the four bytes it reads. -/
theorem spread_nibbles (value : BitVec 32) :
    numberBytes (spread value).toNat 8 =
      (bytesToNibbleList (toBytes (numberBytes value.toNat 4))).map fun n => BitVec.ofNat 8 n.val := by
  have bound := byteNumber_lt (nibbleWord value)
  rw [nibbleWord_length] at bound
  have fits : byteNumber (nibbleWord value) < 2 ^ 64 := by
    rw [show (2 : Nat) ^ 64 = 256 ^ 8 from rfl]; exact bound
  rw [spread_eq, BitVec.toNat_ofNat, Nat.mod_eq_of_lt fits, ← nibbleWord_eq]
  have back := numberBytes_byteNumber (nibbleWord value)
  rwa [nibbleWord_length] at back

/-! ## Folding -/

/-- `fold` undoes `spread`. -/
theorem fold_spread (value : BitVec 32) : fold (spread value) = value := by
  apply BitVec.eq_of_getLsbD_eq
  intro j bound
  have cases : j = 0 ∨ j = 1 ∨ j = 2 ∨ j = 3 ∨ j = 4 ∨ j = 5 ∨ j = 6 ∨ j = 7 ∨ j = 8 ∨ j = 9 ∨ j = 10 ∨ j = 11 ∨ j = 12 ∨ j = 13 ∨ j = 14 ∨ j = 15 ∨ j = 16 ∨ j = 17 ∨ j = 18 ∨ j = 19 ∨ j = 20 ∨ j = 21 ∨ j = 22 ∨ j = 23 ∨ j = 24 ∨ j = 25 ∨ j = 26 ∨ j = 27 ∨ j = 28 ∨ j = 29 ∨ j = 30 ∨ j = 31 := by omega
  rcases cases with rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl
  all_goals simp [fold, spread]

/-- `spread` of `fold` of a word with its high nibbles cleared gives the word back. -/
theorem spread_fold_masked (pairs : BitVec 64) :
    spread (fold (pairs &&& nibblesMask)) = pairs &&& nibblesMask := by
  apply BitVec.eq_of_getLsbD_eq
  intro j bound
  have cases : j = 0 ∨ j = 1 ∨ j = 2 ∨ j = 3 ∨ j = 4 ∨ j = 5 ∨ j = 6 ∨ j = 7 ∨ j = 8 ∨ j = 9 ∨ j = 10 ∨ j = 11 ∨ j = 12 ∨ j = 13 ∨ j = 14 ∨ j = 15 ∨ j = 16 ∨ j = 17 ∨ j = 18 ∨ j = 19 ∨ j = 20 ∨ j = 21 ∨ j = 22 ∨ j = 23 ∨ j = 24 ∨ j = 25 ∨ j = 26 ∨ j = 27 ∨ j = 28 ∨ j = 29 ∨ j = 30 ∨ j = 31 ∨ j = 32 ∨ j = 33 ∨ j = 34 ∨ j = 35 ∨ j = 36 ∨ j = 37 ∨ j = 38 ∨ j = 39 ∨ j = 40 ∨ j = 41 ∨ j = 42 ∨ j = 43 ∨ j = 44 ∨ j = 45 ∨ j = 46 ∨ j = 47 ∨ j = 48 ∨ j = 49 ∨ j = 50 ∨ j = 51 ∨ j = 52 ∨ j = 53 ∨ j = 54 ∨ j = 55 ∨ j = 56 ∨ j = 57 ∨ j = 58 ∨ j = 59 ∨ j = 60 ∨ j = 61 ∨ j = 62 ∨ j = 63 := by omega
  rcases cases with rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl
  all_goals simp [fold, spread]


/-- On a word of eight nibbles, one per byte, `spread` of `fold` gives the word back: `fold` gives
    the four bytes whose nibbles they are. -/
theorem spread_fold (pairs : BitVec 64) (nibbles : pairs &&& nibblesMask = pairs) :
    spread (fold pairs) = pairs := by
  rw [← nibbles]
  exact spread_fold_masked pairs

end NibblesProof
