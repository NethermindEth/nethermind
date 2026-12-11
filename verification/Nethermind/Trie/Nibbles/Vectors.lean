-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Trie.Nibbles.Spec

/-! Spec vectors: `spread` and `fold` against EthLib's `bytesToNibbleList`. -/

namespace NibblesProof.Vectors
open CIL.Safety EthLib.Execution.Trie

/-- EthLib's nibbles of the word's four little-endian bytes, as bytes. -/
def specified (value : BitVec 32) : List (BitVec 8) :=
  (bytesToNibbleList (toBytes (numberBytes value.toNat 4))).map fun n => BitVec.ofNat 8 n.val

def words : List (BitVec 32) := [0, 0x12345678, 0xFFFFFFFF, 0xA0B0C0D0, 0x0F0F0F0F, 0xDEADBEEF]

#guard words.all fun v => numberBytes (spread v).toNat 8 == specified v
#guard words.all fun v => fold (spread v) == v
#guard spread 0x12345678#32 == 0x0201040306050807#64
#guard fold 0x0201040306050807#64 == 0x12345678#32

-- `spread` undoes `fold` on a word of nibbles.
#guard spread (fold 0x0201040306050807#64) == 0x0201040306050807#64

-- Negative controls: low nibble first, or the bytes reversed, are not what `spread` writes.
#guard spread 0x12345678#32 != 0x0102030405060708#64
#guard numberBytes (spread 0x12345678#32).toNat 8 != (specified 0x12345678#32).reverse

end NibblesProof.Vectors
