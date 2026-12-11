-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

/-!
# Nibble expansion, as the IL computes it

`Nibbles.Spread` and `Nibbles.Fold` move between four path bytes and their eight nibbles, one
nibble per byte, high nibble first, with shifts and masks on one `ulong`.
-/

namespace NibblesProof

/-- The 16-bit halves of each 32-bit half. A macro rather than a definition, so the terms the gate
    tactics see keep the literal. -/
macro "halfMask" : term => `((0x0000FFFF0000FFFF : BitVec 64))

/-- The low byte of each 16-bit lane. -/
macro "byteMask" : term => `((0x00FF00FF00FF00FF : BitVec 64))

/-- The low nibble of each 16-bit lane. -/
macro "nibbleMask" : term => `((0x000F000F000F000F : BitVec 64))

/-- The low nibble of every byte: the bits a word of eight nibbles may set. -/
macro "nibblesMask" : term => `((0x0F0F0F0F0F0F0F0F : BitVec 64))

theorem masks_eq :
    halfMask = 0xFFFF#64 ||| 0xFFFF#64 <<< 32 ∧
    byteMask = 0xFF#64 ||| 0xFF#64 <<< 16 ||| 0xFF#64 <<< 32 ||| 0xFF#64 <<< 48 ∧
    nibbleMask = byteMask &&& 0x0F0F0F0F0F0F0F0F#64 ∧
    nibblesMask = nibbleMask ||| nibbleMask <<< 8 := by
  decide

/-- `Nibbles.Spread(uint)`: each of the four bytes into two, its high nibble first. -/
def spread (value : BitVec 32) : BitVec 64 :=
  let v := value.setWidth 64
  let v := (v ||| v <<< 16) &&& halfMask
  let v := (v ||| v <<< 8) &&& byteMask
  ((v >>> 4) &&& nibbleMask) ||| ((v &&& nibbleMask) <<< 8)

/-- `Nibbles.Fold(ulong)`: eight nibble bytes, high nibble first, into four bytes. -/
def fold (pairs : BitVec 64) : BitVec 32 :=
  let packed := ((pairs <<< 4) ||| (pairs >>> 8)) &&& byteMask
  let packed := (packed ||| packed >>> 8) &&& halfMask
  (packed ||| packed >>> 16).setWidth 32

end NibblesProof
