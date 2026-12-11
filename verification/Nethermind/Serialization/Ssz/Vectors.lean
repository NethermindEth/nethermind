-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Serialization.Ssz.Spec

/-! Spec vectors: EthLib's `deserialize` of little-endian fields, against `byteNumber`. -/

namespace SszProof.Vectors
open CIL.Safety EthLib.Serialization.Ssz

/-- The `uintN` EthLib reads from the bytes, or `none` if it refuses them. -/
def decoded (bytes : List (BitVec 8)) : Option Nat :=
  match deserialize (.uint bytes.length) (toSsz bytes) with
  | .ok (.uint n) => some n
  | _ => none

/-- `uint16` 0x0201, `uint32` 0xdeadbeef, `uint64` 2^64 - 1 and 2^56. -/
def fields : List (List (BitVec 8) × Nat) :=
  [([0x01, 0x02], 0x0201),
   ([0xef, 0xbe, 0xad, 0xde], 0xdeadbeef),
   (List.replicate 8 0xff, 2 ^ 64 - 1),
   ([0, 0, 0, 0, 0, 0, 0, 1], 2 ^ 56)]

#guard fields.all fun (bytes, value) => decoded bytes == some value
#guard fields.all fun (bytes, value) => byteNumber bytes == value

/-- Negative controls: big-endian readings differ. -/
#guard decoded [0x01, 0x02] != some 0x0102
#guard byteNumber [0xef, 0xbe, 0xad, 0xde] != 0xefbeadde

/-- EthLib refuses a field one byte short of its width. -/
#guard (match deserialize (.uint 8) (toSsz (List.replicate 7 0)) with
  | .ok _ => false
  | .error _ => true)

end SszProof.Vectors
