-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import EthLib.Base.Proofs.ByteOrder
import EthLib.Serialization.Proofs.Rlp.Item
import EthLib.Serialization.Rlp.Encode

/-!
# The size of an RLP prefix

The number of bytes EthLib's `lengthPrefix` writes before a payload, and the ladder of comparisons
`RlpCodec.LengthOfPrefixed` computes it with.
-/

namespace RlpProof

open EthLib.Serialization.Rlp
open EthLib.Base.ByteOrder (byteLength byteLength_eq_of_bounds)

/-- The longest payload whose encoded size `RlpCodec` computes without overflow, `int.MaxValue - 5`:
    its checked sum adds a prefix of up to five bytes. A macro rather than a definition, so the
    terms the gate tactics see keep the literal. -/
macro "maxPayloadLength" : term => `(2147483642)

theorem maxPayloadLength_eq : (maxPayloadLength : Nat) = (2 ^ 31 - 1) - 5 := rfl

/-- The size of the prefix before a payload of `length` bytes: one byte below 56, else one byte
    and `BE(length)`. -/
def prefixSize (length : Nat) : Nat := if length < 56 then 1 else 1 + byteLength length

/-- Below `2^64`, `lengthPrefix` succeeds with `prefixSize length` bytes. -/
theorem lengthPrefix_ok_size (kind : PayloadKind) (length : Nat) (h : length < 2 ^ 64) :
    ∃ pre, lengthPrefix kind length = .ok pre ∧ pre.size = prefixSize length := by
  unfold lengthPrefix prefixSize
  by_cases hShort : length < 56
  · rw [ite_eq_left_of_eq_true _ _ (eq_true hShort), ite_eq_left_of_eq_true _ _ (eq_true hShort)]
    exact ⟨_, rfl, rfl⟩
  · rw [ite_eq_right_of_eq_false _ _ (eq_false hShort), ite_eq_left_of_eq_true _ _ (eq_true h), ite_eq_right_of_eq_false _ _ (eq_false hShort)]
    try dsimp only
    have one : ∀ b : UInt8, (ByteArray.mk #[b]).size = 1 := fun _ => rfl
    refine ⟨_, rfl, ?_⟩
    rw [ByteArray.size_append, size_bigEndian, one]

/-- A byte string other than a single byte below `0x80` encodes to its prefix, then itself. -/
theorem encodeBytes_ok_size (data : ByteArray) (notSingle : isSingleLowByte data = false)
    (h : data.size < 2 ^ 64) :
    ∃ e, encodeBytes data = .ok e ∧ e.size = prefixSize data.size + data.size := by
  obtain ⟨pre, ok, size⟩ := lengthPrefix_ok_size .bytes data.size h
  refine ⟨pre ++ data, ?_, by rw [ByteArray.size_append, size]⟩
  simp only [encodeBytes, notSingle, Bool.false_eq_true, ↓reduceIte, ok]
  rfl

/-- A single byte below `0x80` is its own encoding. -/
theorem encodeBytes_single (data : ByteArray) (single : isSingleLowByte data = true) :
    encodeBytes data = .ok data := by
  simp only [encodeBytes, single, ↓reduceIte]

/-- `RlpCodec.LengthOfPrefixed`'s ladder: the prefix size by the thresholds of a one-, two-,
    three- and four-byte length. -/
def prefixLadder (length : Nat) : Nat :=
  if length ≤ 55 then 1
  else if length < 0x100 then 2
  else if length < 0x10000 then 3
  else if length < 0x1000000 then 4
  else 5

private theorem byteLength_of {length : Nat} (k lo hi : Nat) (low : (256 : Nat) ^ k = lo)
    (high : (256 : Nat) ^ (k + 1) = hi) (atLeast : lo ≤ length) (below : length < hi) :
    byteLength length = k + 1 :=
  byteLength_eq_of_bounds (by rw [low]; exact atLeast) (by rw [high]; exact below)

/-- Below `2^32`, the ladder is `prefixSize`. -/
theorem prefixLadder_eq (length : Nat) (h : length < 4294967296) :
    prefixLadder length = prefixSize length := by
  unfold prefixLadder prefixSize
  by_cases h1 : length ≤ 55
  · rw [ite_eq_left_of_eq_true _ _ (eq_true h1), ite_eq_left_of_eq_true _ _ (eq_true (by omega : length < 56))]
  rw [ite_eq_right_of_eq_false _ _ (eq_false h1), ite_eq_right_of_eq_false _ _ (eq_false (by omega : ¬length < 56))]
  by_cases h2 : length < 0x100
  · rw [ite_eq_left_of_eq_true _ _ (eq_true h2)]
    have := byteLength_of (length := length) 0 1 256 rfl rfl (by omega) (by omega)
    omega
  rw [ite_eq_right_of_eq_false _ _ (eq_false h2)]
  by_cases h3 : length < 0x10000
  · rw [ite_eq_left_of_eq_true _ _ (eq_true h3)]
    have := byteLength_of (length := length) 1 256 65536 rfl rfl (by omega) (by omega)
    omega
  rw [ite_eq_right_of_eq_false _ _ (eq_false h3)]
  by_cases h4 : length < 0x1000000
  · rw [ite_eq_left_of_eq_true _ _ (eq_true h4)]
    have := byteLength_of (length := length) 2 65536 16777216 rfl rfl (by omega) (by omega)
    omega
  rw [ite_eq_right_of_eq_false _ _ (eq_false h4)]
  have := byteLength_of (length := length) 3 16777216 4294967296 rfl rfl (by omega) (by omega)
  omega

#print axioms prefixLadder_eq

/-- The size of the encoding of a byte string: the byte itself for one byte below `0x80`, else its
    prefix and the bytes. -/
def encodedSize : List (BitVec 8) → Nat
  | [b] => if b.toNat < 0x80 then 1 else prefixSize 1 + 1
  | bytes => prefixSize bytes.length + bytes.length

private theorem encodedSize_cons_cons (a b : BitVec 8) (rest : List (BitVec 8)) :
    encodedSize (a :: b :: rest) = prefixSize (rest.length + 2) + (rest.length + 2) := rfl

/-- Below `2^64` bytes, `encodeBytes` succeeds with `encodedSize` bytes. -/
theorem encodeBytes_ok_encodedSize (data : ByteArray) (h : data.size < 2 ^ 64) :
    ∃ e, encodeBytes data = .ok e ∧
      e.size = encodedSize (data.data.toList.map UInt8.toBitVec) := by
  obtain ⟨⟨bytes⟩⟩ := data
  rcases bytes with _ | ⟨x, _ | ⟨y, rest⟩⟩
  · exact encodeBytes_ok_size _ rfl h
  · by_cases low : x.toNat < 0x80
    · have single : isSingleLowByte ⟨⟨[x]⟩⟩ = true := by
        unfold isSingleLowByte
        split
        · rw [decide_eq_true_eq]
          exact (UInt8.lt_iff_toNat_lt.mpr low : x < 0x80)
        · rename_i sized
          exact absurd rfl sized
      refine ⟨_, encodeBytes_single _ single, ?_⟩
      simp [encodedSize, ByteArray.size, low]
    · have single : isSingleLowByte ⟨⟨[x]⟩⟩ = false := by
        unfold isSingleLowByte
        split
        · rw [decide_eq_false_iff_not]
          exact fun below => low (UInt8.lt_iff_toNat_lt.mp (below : x < 0x80))
        · rfl
      obtain ⟨e, ok, size⟩ := encodeBytes_ok_size _ single h
      refine ⟨e, ok, ?_⟩
      rw [size]
      simp [encodedSize, ByteArray.size, low]
  · obtain ⟨e, ok, size⟩ := encodeBytes_ok_size _ rfl h
    refine ⟨e, ok, ?_⟩
    rw [size, List.map_cons, List.map_cons, encodedSize_cons_cons]
    simp [ByteArray.size]

#print axioms encodeBytes_ok_encodedSize

-- `prefixSize` at the edges of each form.
#guard [0, 55, 56, 255, 256, 65535, 65536, 16777215, 16777216, 2147483647].map prefixSize ==
  [1, 1, 2, 2, 3, 3, 4, 4, 5, 5]
#guard [0, 55, 56, 255, 256, 65535, 65536, 16777215, 16777216, 2147483647].all fun n =>
  prefixLadder n == prefixSize n

end RlpProof
