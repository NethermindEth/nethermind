-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-!
# RLPx frame sizes, as words

`Frame.CalculatePadding(int)` and `SnappyDecoder.IsWithinSizeLimit(int)`
(`Nethermind.Network/Rlpx/`) over the words of their arguments. The gates `CalculatePadding-scalar`
and `IsWithinSizeLimit-scalar` prove that the compiled methods compute `calculatePadding` and
`isWithinSizeLimit`; `Model.lean` relates them to EthLib.

This module imports no spec, so the gates build without EthLib.
-/

namespace RlpxProof

/-- `Frame.BlockSize`: a frame header, a MAC and a cipher block each take this many bytes. -/
macro "blockSize" : term => `(16)

/-- `SnappyParameters.MaxSnappyLength`, 16 MiB: the most bytes a packet may hold, compressed or
    not, and the largest uncompressed length a Snappy block may declare. -/
macro "maxSnappyLength" : term => `(16777216)

/-- `ZeroFrameDecoder.DefaultMaxInboundFrameSize`, 12 MiB: the largest frame payload the decoder
    takes unless its constructor is given another limit. -/
macro "defaultMaxInboundFrameSize" : term => `(12582912)

/-- `size % BlockSize` in `int` arithmetic: CIL `rem`, the truncated remainder. -/
def blockRemainder (size : BitVec 32) : BitVec 32 :=
  BitVec.ofInt 32 (size.toInt.tmod blockSize)

/-- `Frame.CalculatePadding(int size)`: `size % BlockSize == 0 ? 0 : BlockSize - size % BlockSize`. -/
def calculatePadding (size : BitVec 32) : BitVec 32 :=
  if blockRemainder size = 0 then 0 else BitVec.ofNat 32 blockSize - blockRemainder size

/-- `SnappyDecoder.IsWithinSizeLimit(int length)`: 1 when `length ≤ MaxSnappyLength` as `int`s,
    else 0. -/
def isWithinSizeLimit (length : BitVec 32) : BitVec 32 :=
  if (BitVec.ofNat 32 maxSnappyLength).slt length = true then 0 else 1

/-- The padding of a size that is not negative is the gap to the next multiple of `blockSize`. -/
theorem calculatePadding_ofNat {size : Nat} (small : size < 2 ^ 31) :
    (calculatePadding (BitVec.ofNat 32 size)).toNat = (blockSize - size % blockSize) % blockSize := by
  have toInt : (BitVec.ofNat 32 size).toInt = (size : Int) := by
    rw [BitVec.toInt_eq_toNat_of_lt (by simp only [BitVec.toNat_ofNat, Nat.reducePow]; omega)]
    simp only [BitVec.toNat_ofNat, Nat.reducePow]
    omega
  have remainder : blockRemainder (BitVec.ofNat 32 size) = BitVec.ofNat 32 (size % blockSize) := by
    unfold blockRemainder
    rw [toInt, Int.tmod_eq_emod_of_nonneg (by omega)]
    rw [show (size : Int) % blockSize = ((size % blockSize : Nat) : Int) by omega,
      BitVec.ofInt_natCast]
  unfold calculatePadding
  rw [remainder]
  have lt : size % blockSize < blockSize := Nat.mod_lt _ (by decide)
  split <;> bv_omega

/-- `isWithinSizeLimit` over the signed reading of its argument. -/
theorem isWithinSizeLimit_eq (length : BitVec 32) :
    isWithinSizeLimit length = if length.toInt ≤ maxSnappyLength then 1 else 0 := by
  unfold isWithinSizeLimit
  have limit : (BitVec.ofNat 32 maxSnappyLength).toInt = maxSnappyLength := by first | rfl | decide
  by_cases within : length.toInt ≤ maxSnappyLength
  · have notOver : ¬ ((BitVec.ofNat 32 maxSnappyLength).slt length = true) := by
      rw [BitVec.slt_iff_toInt_lt, limit]; omega
    rw [if_neg notOver, if_pos within]
  · have over : (BitVec.ofNat 32 maxSnappyLength).slt length = true := by
      rw [BitVec.slt_iff_toInt_lt, limit]; omega
    rw [if_pos over, if_neg within]

end RlpxProof
