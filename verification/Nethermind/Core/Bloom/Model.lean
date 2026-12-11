-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.ScalarIntrinsics
import CIL.Safety.BufferContents

/-!
# The logs Bloom filter, as words

The admitted Bloom helpers, written over the words and bytes they compute with. Each gate proves
that the compiled method computes the function of the same name here; `applyDigest` is a
transcription without a gate yet. `Spec.lean` relates these functions to EthLib's
`Execution/Blocks/Bloom`.
-/

namespace BloomProof
open CIL CIL.Safety

/-! ## Constants -/

/-- `Bloom.ByteLength`, the bytes of a filter. A macro rather than a definition, so the terms the
    gate tactics see keep the literal. -/
macro "bloomBytes" : term => `(256)

/-- `bloomBytes` holds the 2048 bits of a filter. -/
theorem bloomBytes_eq : (bloomBytes : Nat) = 2048 / 8 := rfl

/-- The bytes of the hash the C# reads as one `ulong`: the three big-endian pairs, then two more. -/
macro "digestBytes" : term => `(8)

/-- `digestBytes` covers the three pairs of the Yellow Paper's `m(x, i)`, `i` in `{0, 2, 4}`. -/
theorem digestBytes_eq : (digestBytes : Nat) = 3 * 2 + 2 := rfl

/-- `sizeof(BloomExtract)`: the one `ulong` of indexes the extract holds. -/
macro "extractBytes" : term => `(8)

/-- `extractBytes` is the bytes of a `ulong`. -/
theorem extractBytes_eq : (extractBytes : Nat) = 64 / 8 := rfl

/-- `0x07FF`, which keeps the 11 bits of a pair that select one of the 2048 bits. -/
macro "bitMask" : term => `(2047)

/-- `bitMask` is the bits below 2048. -/
theorem bitMask_eq : (bitMask : Nat) = 2 ^ 11 - 1 := rfl

/-! ## Reading the hash -/

/-- `Unsafe.ReadUnaligned<ulong>` of the hash: its first `digestBytes` bytes, least significant
    first. -/
def digestWord (digest : List (BitVec 8)) : BitVec 64 :=
  BitVec.ofNat 64 (byteNumber (digest.take digestBytes))

/-- `Bloom.ReadIndexBits`: the word reversed, so the hash's first byte is its most significant. -/
def readIndexBits (word : BitVec 64) : BitVec 64 :=
  reverseBytes word

/-- `BloomExtract.Index1`, `Index2` and `Index3`, with `shift` 48, 32 and 16:
    `2047 - (int)((indexes >> shift) & 0x07FF)`. -/
def index (indexes : BitVec 64) (shift : Nat) : BitVec 32 :=
  bitMask - ((indexes >>> shift) &&& bitMask).setWidth 32

/-! ## Setting the bits of an entry -/

/-- The byte of the filter that one pair of `ApplyDigestToSingleBloom` sets:
    `(byte)(~ReverseEndianness(digestWord) >> shift)`, with `shift` 51, 35 or 19. -/
def byteIndex (word : BitVec 64) (shift : Nat) : Nat :=
  ((~~~readIndexBits word) >>> shift).toNat % 256

/-- The bit within that byte: `(byte)(1 << ((int)(digestWord >> shift) & 7))`, with `shift` 8,
    24 or 40. -/
def bitMaskOf (word : BitVec 64) (shift : Nat) : BitVec 8 :=
  BitVec.twoPow 8 ((word >>> shift).toNat % 8)

/-- `Unsafe.Add(ref bloom, index) |= mask`. -/
def orAt (bloom : List (BitVec 8)) (index : Nat) (mask : BitVec 8) : List (BitVec 8) :=
  bloom.set index (bloom.getD index 0 ||| mask)

/-- `Bloom.Batcher.ApplyDigestToSingleBloom(digestWord, ref bloom)`: the three bits of the entry
    whose hash starts with `digestWord`, ORed into the filter's bytes. -/
def applyDigest (word : BitVec 64) (bloom : List (BitVec 8)) : List (BitVec 8) :=
  orAt (orAt (orAt bloom (byteIndex word 51) (bitMaskOf word 8)) (byteIndex word 35)
    (bitMaskOf word 24)) (byteIndex word 19) (bitMaskOf word 40)

end BloomProof
