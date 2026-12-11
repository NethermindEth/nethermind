-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-!
# Child references, as the IL computes them

A trie node holds each child either in place, when the child's encoding is shorter than a hash, or
by the hash of that encoding. These are the compiled helpers that read or decide that rule, written
over the words they compute with. Each gate proves that its method computes the function of the
same name here; `Spec.lean` relates them to EthLib.
-/

namespace TrieNodeProof

/-! ## Constants -/

/-- `Hash256.Size`: the bytes of a hash. A child whose encoding has fewer is held in place. -/
macro "hashSize" : term => `(32)

/-- The RLP prefix of the empty byte string: an absent child. -/
macro "emptyString" : term => `(0x80)

/-- The RLP prefix of a 32-byte string: a child held by hash. -/
macro "hashString" : term => `(0xa0)

/-- The RLP prefix of the empty list: short lists start here. -/
macro "listOffset" : term => `(0xc0)

/-- `MaxBatchableRlpLength`: the longest encoding the batched hash kernels take, four Keccak rate
    blocks less the padding byte. -/
macro "maxBatchableLength" : term => `(543)

/-- The Keccak-256 rate, in bytes. -/
macro "keccakRate" : term => `(136)

theorem constants_eq :
    (hashString : Nat) = emptyString + hashSize ∧
    (maxBatchableLength : Nat) = 4 * keccakRate - 1 := by
  decide

/-! ## The methods -/

/-- `TrieNodeDecoder.CanonicalChildRlpLength(int)`: `prefix - 0x7F - (prefix & 0x40)`, the bytes of
    a branch child whose encoding starts with `prefix`. -/
def canonicalChildLength (byte : BitVec 32) : BitVec 32 :=
  byte - 0x7F - (byte &&& 0x40)

/-- `SecuredTrieNodeValidator.IsEmbeddedChild(nint)`: `(nuint)(prefix - 0xc0) < Hash256.Size - 1`,
    as the `0` or `1` the IL returns. -/
def embeddedChild (byte : BitVec 64) : BitVec 32 :=
  if byte - 0xC0#64 < 31#64 then 1 else 0

/-- `TrieNode.IsBatchableBranchRlp(int)`: `length is >= Hash256.Size and <= MaxBatchableRlpLength`,
    as the `0` or `1` the IL returns: a signed `blt` past the first test, then `cgt` and `ceq 0`. -/
def batchable (length : BitVec 32) : BitVec 32 :=
  if length.toInt < 32 then 0
  else if (if 543 < length.toInt then (1 : BitVec 32) else 0) = 0 then 1 else 0

/-- The constants of `embeddedChild`, by name. -/
theorem embeddedChild_eq (byte : BitVec 64) :
    embeddedChild byte = if (byte - listOffset).toNat < hashSize - 1 then 1 else 0 := by
  unfold embeddedChild
  exact if_congr Iff.rfl rfl rfl

/-- `batchable` is the signed range test of the C#. -/
theorem batchable_eq (length : BitVec 32) :
    batchable length = if hashSize ≤ length.toInt ∧ length.toInt ≤ maxBatchableLength then 1 else 0 := by
  unfold batchable
  by_cases small : length.toInt < 32
  · have outside : ¬(32 ≤ length.toInt ∧ length.toInt ≤ 543) := by omega
    rw [if_pos small, if_neg outside]
  · by_cases large : 543 < length.toInt
    · have outside : ¬(32 ≤ length.toInt ∧ length.toInt ≤ 543) := by omega
      rw [if_neg small, if_pos large, if_neg (show ¬(1 : BitVec 32) = 0 by decide), if_neg outside]
    · have inside : 32 ≤ length.toInt ∧ length.toInt ≤ 543 := by omega
      rw [if_neg small, if_neg large, if_pos (show (0 : BitVec 32) = 0 from rfl), if_pos inside]

end TrieNodeProof
