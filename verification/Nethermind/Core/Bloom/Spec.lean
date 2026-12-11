-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Core.Bloom.Model
import EthLib.Execution.Proofs.Blocks.Bloom

/-!
# The Bloom helpers against EthLib

`index_eq` makes `BloomExtract.Index1`, `Index2` and `Index3` of an entry's hash the Yellow Paper's
bit positions `2047 - m(x, i)` of EthLib's `Bloom.bits`, counted from the first byte.

`applyDigest_eq` makes `ApplyDigestToSingleBloom` OR EthLib's `Bloom.ofEntry` into the 256 bytes of
any filter, and `applyDigests_eq` makes one call per address and topic produce EthLib's `logsBloom`.
-/

namespace BloomProof
open CIL CIL.Safety
open EthLib.Base EthLib.Execution.Blocks
open EthLib.Cryptography.Hash.Keccak (keccak256)

/-! ## Reversing the bytes of a word -/

/-- The low `n` bytes of `x`, least significant first, read back most significant first. -/
def reversedPrefix (x : Nat) : Nat → Nat
  | 0 => 0
  | n + 1 => reversedPrefix x n * 256 + x / 256 ^ n % 256

theorem reversedPrefix_lt (x n : Nat) : reversedPrefix x n < 256 ^ n := by
  induction n with
  | zero => simp [reversedPrefix]
  | succ n ih =>
    have digit : x / 256 ^ n % 256 < 256 := Nat.mod_lt _ (by decide)
    have scaled := Nat.mul_le_mul_right 256 (Nat.succ_le_of_lt ih)
    rw [Nat.succ_mul] at scaled
    rw [Nat.pow_succ]
    simp only [reversedPrefix]
    omega

/-- The first `n ≤ 8` steps of `reverseBytes` on a word read its low `n` bytes back. -/
theorem reverseBytes_fold (x : BitVec 64) (n : Nat) (within : n ≤ 8) :
    ((List.range n).foldl (fun (result : BitVec 64) i => (result <<< 8) ||| ((x >>> (8 * i)) &&& 255))
      (0 : BitVec 64)).toNat =
      reversedPrefix x.toNat n := by
  induction n with
  | zero => rfl
  | succ n ih =>
    rw [List.range_succ]
    simp only [List.foldl_append, List.foldl_cons, List.foldl_nil]
    rw [BitVec.toNat_or, BitVec.toNat_shiftLeft, ih (by omega), BitVec.toNat_and,
      BitVec.toNat_ushiftRight]
    have lt := reversedPrefix_lt x.toNat n
    have small : 256 ^ n ≤ 256 ^ 7 := Nat.pow_le_pow_right (by decide) (by omega)
    have fits : reversedPrefix x.toNat n <<< 8 < 2 ^ 64 := by
      rw [Nat.shiftLeft_eq]
      omega
    have mask : (255 : BitVec 64).toNat = 2 ^ 8 - 1 := rfl
    have digit : x.toNat >>> (8 * n) % 2 ^ 8 < 2 ^ 8 := Nat.mod_lt _ (by decide)
    rw [Nat.mod_eq_of_lt fits, mask, Nat.and_two_pow_sub_one_eq_mod,
      ← Nat.shiftLeft_add_eq_or_of_lt digit, Nat.shiftLeft_eq, Nat.shiftRight_eq_div_pow,
      Nat.pow_mul]
    first
      | rfl
      | simp only [reversedPrefix, Nat.reducePow]

/-- `reverseBytes` reads the eight bytes of a word back, most significant first. -/
theorem reverseBytes_toNat (x : BitVec 64) : (reverseBytes x).toNat = reversedPrefix x.toNat 8 :=
  reverseBytes_fold x 8 (Nat.le_refl _)

theorem reversedPrefix_eight (x : Nat) : reversedPrefix x 8 =
    ((((((((0 * 256 + x / 256 ^ 0 % 256) * 256 + x / 256 ^ 1 % 256) * 256 + x / 256 ^ 2 % 256) *
      256 + x / 256 ^ 3 % 256) * 256 + x / 256 ^ 4 % 256) * 256 + x / 256 ^ 5 % 256) * 256 +
      x / 256 ^ 6 % 256) * 256 + x / 256 ^ 7 % 256) := by
  first
    | rfl
    | simp only [reversedPrefix]

/-! ## The digest word -/

/-- Byte `i` of the number some bytes encode, least significant first, is the byte at `i`. -/
theorem byteNumber_digit (bytes : List (BitVec 8)) (i : Nat) :
    byteNumber bytes / 256 ^ i % 256 = (bytes.getD i 0).toNat := by
  induction bytes generalizing i with
  | nil => simp [byteNumber]
  | cons byte bytes ih =>
    have small := byte.isLt
    cases i with
    | zero =>
      rw [byteNumber_cons, Nat.pow_zero, Nat.div_one, List.getD_cons_zero]
      omega
    | succ i =>
      rw [byteNumber_cons, Nat.pow_succ, Nat.mul_comm (256 ^ i) 256, ← Nat.div_div_eq_div_mul,
        show (byte.toNat + 256 * byteNumber bytes) / 256 = byteNumber bytes by omega, ih,
        List.getD_cons_succ]

/-- The digest word is the number its first `digestBytes` bytes encode. -/
theorem digestWord_toNat (digest : List (BitVec 8)) :
    (digestWord digest).toNat = byteNumber (digest.take digestBytes) := by
  rw [digestWord, BitVec.toNat_ofNat, Nat.mod_eq_of_lt]
  have bound := byteNumber_lt (digest.take digestBytes)
  have widened := Nat.pow_le_pow_right (show 0 < 256 by decide)
    (List.length_take_le digestBytes digest)
  exact Nat.lt_of_lt_of_le bound (Nat.le_trans widened (by decide))

/-- Byte `i` of a hash, as a number. -/
def digestByte (digest : List (BitVec 8)) (i : Nat) : Nat :=
  (digest.getD i 0).toNat

theorem digestByte_lt (digest : List (BitVec 8)) (i : Nat) : digestByte digest i < 256 :=
  (digest.getD i 0).isLt

theorem digestWord_digit (digest : List (BitVec 8)) {i : Nat} (inside : i < digestBytes) :
    (digestWord digest).toNat / 256 ^ i % 256 = digestByte digest i := by
  rw [digestWord_toNat, byteNumber_digit, digestByte, List.getD_eq_getElem?_getD,
    List.getD_eq_getElem?_getD, List.getElem?_take_of_lt inside]

/-- `ReadIndexBits` of the digest word: the first eight bytes of the hash, big-endian. -/
theorem readIndexBits_toNat (digest : List (BitVec 8)) :
    (readIndexBits (digestWord digest)).toNat =
      digestByte digest 0 * 256 ^ 7 + digestByte digest 1 * 256 ^ 6 +
        digestByte digest 2 * 256 ^ 5 + digestByte digest 3 * 256 ^ 4 +
        digestByte digest 4 * 256 ^ 3 + digestByte digest 5 * 256 ^ 2 +
        digestByte digest 6 * 256 + digestByte digest 7 := by
  rw [readIndexBits, reverseBytes_toNat, reversedPrefix_eight,
    digestWord_digit digest (i := 0) (by decide), digestWord_digit digest (i := 1) (by decide),
    digestWord_digit digest (i := 2) (by decide), digestWord_digit digest (i := 3) (by decide),
    digestWord_digit digest (i := 4) (by decide), digestWord_digit digest (i := 5) (by decide),
    digestWord_digit digest (i := 6) (by decide), digestWord_digit digest (i := 7) (by decide)]
  omega

/-- The Yellow Paper's `m(x, i)`: the pair of hash bytes at `i`, big-endian, modulo 2048. -/
def pairBit (digest : List (BitVec 8)) (i : Nat) : Nat :=
  (digestByte digest i * 256 + digestByte digest (i + 1)) % 2048

theorem pairBit_lt (digest : List (BitVec 8)) (i : Nat) : pairBit digest i < 2048 :=
  Nat.mod_lt _ (by decide)

/-! ## `BloomExtract` -/

theorem index_toNat (indexes : BitVec 64) (shift : Nat) :
    (index indexes shift).toNat = 2047 - indexes.toNat / 2 ^ shift % 2048 := by
  have mask : (2047 : BitVec 64).toNat = 2 ^ 11 - 1 := rfl
  have top : (2047 : BitVec 32).toNat = 2047 := rfl
  rw [index, BitVec.toNat_sub, BitVec.toNat_setWidth, BitVec.toNat_and, BitVec.toNat_ushiftRight,
    mask, Nat.and_two_pow_sub_one_eq_mod, Nat.shiftRight_eq_div_pow, top]
  omega

/-- `Index1`, `Index2` and `Index3` of an entry's `ReadIndexBits` are `2047 - m(x, i)` for `i` in
    `{0, 2, 4}`: bit `m(x, i)` counted from the last bit of the filter is bit `2047 - m(x, i)`
    counted from the first, the Yellow Paper's `B_j`. -/
theorem index_readIndexBits (digest : List (BitVec 8)) :
    (index (readIndexBits (digestWord digest)) 48).toNat = 2047 - pairBit digest 0 ∧
      (index (readIndexBits (digestWord digest)) 32).toNat = 2047 - pairBit digest 2 ∧
      (index (readIndexBits (digestWord digest)) 16).toNat = 2047 - pairBit digest 4 := by
  have := digestByte_lt digest 0
  have := digestByte_lt digest 1
  have := digestByte_lt digest 2
  have := digestByte_lt digest 3
  have := digestByte_lt digest 4
  have := digestByte_lt digest 5
  have := digestByte_lt digest 6
  have := digestByte_lt digest 7
  simp only [index_toNat, readIndexBits_toNat, pairBit, Nat.reducePow, Nat.reduceAdd]
  refine ⟨?_, ?_, ?_⟩ <;> omega

/-! ## `ApplyDigestToSingleBloom` -/

theorem byteIndex_toNat (word : BitVec 64) (shift : Nat) :
    byteIndex word shift = (2 ^ 64 - 1 - (readIndexBits word).toNat) / 2 ^ shift % 256 := by
  rw [byteIndex, BitVec.toNat_ushiftRight, BitVec.toNat_not, Nat.shiftRight_eq_div_pow]

/-- The bytes `ApplyDigestToSingleBloom` sets hold bits `m(x, i)` of the filter, counted from its
    last byte: `255 - m(x, i) / 8`. -/
theorem byteIndex_digestWord (digest : List (BitVec 8)) :
    byteIndex (digestWord digest) 51 = 255 - pairBit digest 0 / 8 ∧
      byteIndex (digestWord digest) 35 = 255 - pairBit digest 2 / 8 ∧
      byteIndex (digestWord digest) 19 = 255 - pairBit digest 4 / 8 := by
  have := digestByte_lt digest 0
  have := digestByte_lt digest 1
  have := digestByte_lt digest 2
  have := digestByte_lt digest 3
  have := digestByte_lt digest 4
  have := digestByte_lt digest 5
  have := digestByte_lt digest 6
  have := digestByte_lt digest 7
  simp only [byteIndex_toNat, readIndexBits_toNat, pairBit, Nat.reducePow, Nat.reduceAdd]
  refine ⟨?_, ?_, ?_⟩ <;> omega

/-- The masks `ApplyDigestToSingleBloom` ORs in are bits `m(x, i) % 8` of those bytes. -/
theorem bitMaskOf_digestWord (digest : List (BitVec 8)) :
    bitMaskOf (digestWord digest) 8 = BitVec.twoPow 8 (pairBit digest 0 % 8) ∧
      bitMaskOf (digestWord digest) 24 = BitVec.twoPow 8 (pairBit digest 2 % 8) ∧
      bitMaskOf (digestWord digest) 40 = BitVec.twoPow 8 (pairBit digest 4 % 8) := by
  have d1 := digestWord_digit digest (i := 1) (by decide)
  have d3 := digestWord_digit digest (i := 3) (by decide)
  have d5 := digestWord_digit digest (i := 5) (by decide)
  simp only [Nat.reducePow, Nat.pow_one] at d1 d3 d5
  simp only [bitMaskOf, BitVec.toNat_ushiftRight, Nat.shiftRight_eq_div_pow, pairBit, Nat.reducePow,
    Nat.reduceAdd]
  refine ⟨congrArg (BitVec.twoPow 8) ?_, congrArg (BitVec.twoPow 8) ?_,
    congrArg (BitVec.twoPow 8) ?_⟩ <;> omega

/-- The 256 bytes of a filter, EthLib's `Bloom.toBytes`, as the C# holds them. -/
def bloomBytesOf (bloom : BitVec 2048) : List (BitVec 8) :=
  (Bloom.toBytes bloom).toList.map UInt8.toBitVec

theorem bloomBytesOf_length (bloom : BitVec 2048) : (bloomBytesOf bloom).length = bloomBytes := by
  simp [bloomBytesOf]

theorem bloomBytesOf_getElem (bloom : BitVec 2048) {i : Nat} (h : i < (bloomBytesOf bloom).length) :
    (bloomBytesOf bloom)[i] = BitVec.ofNat 8 (bloom.toNat / 256 ^ (256 - 1 - i) % 256) := by
  have inside : i < 256 := by simpa [bloomBytesOf_length] using h
  simp only [bloomBytesOf, List.getElem_map, Vector.getElem_toList, Bloom.toBytes]
  rw [ByteOrder.getElem_toBE inside]
  rfl

theorem bloomBytesOf_getD (bloom : BitVec 2048) {i : Nat} (inside : i < 256) :
    (bloomBytesOf bloom).getD i 0 = BitVec.ofNat 8 (bloom.toNat / 256 ^ (256 - 1 - i) % 256) := by
  have h : i < (bloomBytesOf bloom).length := by rw [bloomBytesOf_length]; exact inside
  rw [List.getD_eq_getElem?_getD, List.getElem?_eq_getElem h, Option.getD_some,
    bloomBytesOf_getElem]

/-- The byte at `j` of a number with bit `k` set, counted from the least significant byte. -/
theorem digit_or_twoPow (x k j : Nat) :
    (x ||| 2 ^ k) / 256 ^ j % 256 =
      x / 256 ^ j % 256 ||| (if j = k / 8 then 2 ^ (k % 8) else 0) := by
  have bytes : (256 : Nat) ^ j = 2 ^ (8 * j) := by rw [Nat.pow_mul]
  rw [bytes, show (256 : Nat) = 2 ^ 8 from rfl]
  apply Nat.eq_of_testBit_eq
  intro t
  simp only [Nat.testBit_mod_two_pow, Nat.testBit_div_two_pow, Nat.testBit_or, Nat.testBit_two_pow]
  split
  · rename_i same
    rw [Nat.testBit_two_pow]
    by_cases low : t < 8
    · have iff : (k = t + 8 * j) = (k % 8 = t) := propext ⟨fun _ => by omega, fun _ => by omega⟩
      simp [low, iff]
    · have ne : ¬ k % 8 = t := by omega
      simp [low, ne]
  · rename_i other
    by_cases low : t < 8
    · have ne : ¬ k = t + 8 * j := by omega
      simp [low, ne]
    · simp [low]

/-- Setting bit `k` of a filter ORs bit `k % 8` into its byte `255 - k / 8`. -/
theorem orAt_bloomBytesOf (bloom : BitVec 2048) {k : Nat} (below : k < 2048) :
    orAt (bloomBytesOf bloom) (255 - k / 8) (BitVec.twoPow 8 (k % 8)) =
      bloomBytesOf (bloom ||| BitVec.twoPow 2048 k) := by
  apply List.ext_getElem
  · simp [orAt, bloomBytesOf_length]
  · intro i hl hr
    have inside : i < 256 := by simpa [bloomBytesOf_length] using hr
    rw [bloomBytesOf_getElem _ hr, BitVec.toNat_or, BitVec.toNat_twoPow_of_lt below,
      digit_or_twoPow]
    simp only [orAt, List.getElem_set]
    by_cases same : 255 - k / 8 = i
    · rw [if_pos same, if_pos (by omega)]
      subst same
      rw [bloomBytesOf_getD _ (by omega)]
      have digit : bloom.toNat / 256 ^ (256 - 1 - (255 - k / 8)) % 256 < 2 ^ 8 :=
        Nat.mod_lt _ (by decide)
      have bit : 2 ^ (k % 8) < 2 ^ 8 := Nat.pow_lt_pow_right (by decide) (Nat.mod_lt _ (by decide))
      apply BitVec.eq_of_toNat_eq
      rw [BitVec.toNat_or, BitVec.toNat_ofNat, BitVec.toNat_ofNat, BitVec.toNat_twoPow,
        Nat.mod_eq_of_lt digit, Nat.mod_eq_of_lt bit, Nat.mod_eq_of_lt (Nat.or_lt_two_pow digit bit)]
    · rw [if_neg same, if_neg (by omega), Nat.or_zero, bloomBytesOf_getElem]

/-- `ApplyDigestToSingleBloom` sets bits `m(x, 0)`, `m(x, 2)` and `m(x, 4)` of a filter. -/
theorem applyDigest_bloomBytesOf (digest : List (BitVec 8)) (bloom : BitVec 2048) :
    applyDigest (digestWord digest) (bloomBytesOf bloom) =
      bloomBytesOf (bloom ||| BitVec.twoPow 2048 (pairBit digest 0) |||
        BitVec.twoPow 2048 (pairBit digest 2) ||| BitVec.twoPow 2048 (pairBit digest 4)) := by
  obtain ⟨b0, b2, b4⟩ := byteIndex_digestWord digest
  obtain ⟨m0, m2, m4⟩ := bitMaskOf_digestWord digest
  rw [applyDigest, b0, m0, orAt_bloomBytesOf _ (pairBit_lt _ _), b2, m2,
    orAt_bloomBytesOf _ (pairBit_lt _ _), b4, m4, orAt_bloomBytesOf _ (pairBit_lt _ _)]

/-! ## Against EthLib -/

/-- The bytes of a Keccak-256 hash, as the C# holds them. -/
def digestOf {n : Nat} (hash : Vector UInt8 n) : List (BitVec 8) :=
  hash.toList.map UInt8.toBitVec

theorem digestByte_digestOf {n : Nat} (hash : Vector UInt8 n) {i : Nat} (inside : i < n) :
    digestByte (digestOf hash) i = hash[i].toNat := by
  simp [digestByte, digestOf, List.getD_eq_getElem?_getD, Vector.getElem?_eq_getElem inside]

/-- `x ||| 0 = x`, with the literal zero EthLib's folds end in. -/
theorem or_zero' {w : Nat} (x : BitVec w) : x ||| 0 = x := BitVec.or_zero

/-- EthLib's three bits of an entry are `pairBit` of its hash at 0, 2 and 4. -/
theorem bits_eq (entry : ByteArray) :
    Bloom.bits entry = [pairBit (digestOf (keccak256 entry)) 0,
      pairBit (digestOf (keccak256 entry)) 2, pairBit (digestOf (keccak256 entry)) 4] := by
  have k : ∀ {i : Nat}, i < 6 → i < EthLib.Cryptography.Hash.Keccak.DIGEST_LEN_256 := fun h => by
    change _ < 32; omega
  simp only [Bloom.bits, pairBit, Nat.reduceAdd, digestByte_digestOf _ (k (i := 0) (by decide)),
    digestByte_digestOf _ (k (i := 1) (by decide)), digestByte_digestOf _ (k (i := 2) (by decide)),
    digestByte_digestOf _ (k (i := 3) (by decide)), digestByte_digestOf _ (k (i := 4) (by decide)),
    digestByte_digestOf _ (k (i := 5) (by decide))]

/-- `BloomExtract.Index1`, `Index2` and `Index3` of an entry are EthLib's bits of the entry,
    counted from the first bit of the filter. -/
theorem index_eq (entry : ByteArray) :
    [(index (readIndexBits (digestWord (digestOf (keccak256 entry)))) 48).toNat,
      (index (readIndexBits (digestWord (digestOf (keccak256 entry)))) 32).toNat,
      (index (readIndexBits (digestWord (digestOf (keccak256 entry)))) 16).toNat] =
      (Bloom.bits entry).map (2047 - ·) := by
  obtain ⟨i1, i2, i3⟩ := index_readIndexBits (digestOf (keccak256 entry))
  rw [i1, i2, i3, bits_eq]
  rfl

theorem ofEntry_eq (entry : ByteArray) :
    Bloom.ofEntry entry = BitVec.twoPow 2048 (pairBit (digestOf (keccak256 entry)) 0) |||
      (BitVec.twoPow 2048 (pairBit (digestOf (keccak256 entry)) 2) |||
        (BitVec.twoPow 2048 (pairBit (digestOf (keccak256 entry)) 4) ||| 0)) := by
  rw [Bloom.ofEntry, bits_eq]
  rfl

theorem or_rotate {w : Nat} (x a b c : BitVec w) : x ||| a ||| b ||| c = a ||| (b ||| c) ||| x := by
  rw [BitVec.or_comm (a ||| (b ||| c)) x, ← BitVec.or_assoc, ← BitVec.or_assoc]

/-- `ApplyDigestToSingleBloom`, given the digest of an entry, ORs EthLib's filter of the entry into
    the bytes of any filter. -/
theorem applyDigest_eq (entry : ByteArray) (bloom : BitVec 2048) :
    applyDigest (digestWord (digestOf (keccak256 entry))) (bloomBytesOf bloom) =
      bloomBytesOf (Bloom.ofEntry entry ||| bloom) := by
  rw [applyDigest_bloomBytesOf, ofEntry_eq, or_zero']
  exact congrArg bloomBytesOf (or_rotate _ _ _ _)

/-- The step `Bloom.Add` takes for each address and topic: `ApplyDigestToSingleBloom` with the
    first `digestBytes` bytes of its Keccak-256 hash. -/
def addEntry (bloom : List (BitVec 8)) (entry : ByteArray) : List (BitVec 8) :=
  applyDigest (digestWord (digestOf (keccak256 entry))) bloom

theorem addEntries_eq (entries : List ByteArray) (bloom : BitVec 2048) :
    entries.foldl addEntry (bloomBytesOf bloom) =
      bloomBytesOf ((entries.map Bloom.ofEntry).foldr (· ||| ·) 0 ||| bloom) := by
  induction entries generalizing bloom with
  | nil => simp
  | cons entry entries ih =>
    rw [List.foldl_cons, addEntry, applyDigest_eq, ih, List.map_cons, List.foldr_cons]
    congr 1
    first
      | ac_rfl
      | rw [BitVec.or_assoc]

/-- One `ApplyDigestToSingleBloom` per address and topic of some logs, from the empty filter, gives
    EthLib's `logsBloom` of the logs. -/
theorem addEntries_logsBloom (logs : List Log) :
    (logs.flatMap Bloom.entries).foldl addEntry (List.replicate bloomBytes 0) =
      (logsBloom logs).toList.map UInt8.toBitVec := by
  have empty : List.replicate bloomBytes (0 : BitVec 8) = bloomBytesOf 0 := by
    apply List.ext_getElem
    · rw [List.length_replicate, bloomBytesOf_length]
    · intro i _ h
      have zero : (0 : BitVec 2048).toNat = 0 := BitVec.toNat_zero
      rw [bloomBytesOf_getElem _ h, List.getElem_replicate, zero, Nat.zero_div, Nat.zero_mod]
      rfl
  rw [empty, addEntries_eq, or_zero']
  unfold bloomBytesOf logsBloom Bloom.ofLogs
  rfl

end BloomProof
