-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL

/-! `KzgPolynomialCommitments.BlsModulusBigEndian`, the span over static data that
    `IsCanonicalFieldElement` compares `z` and `y` with, holds the 32 big-endian bytes of the
    BLS12-381 scalar field order. -/

namespace KzgProof.BlsModulus
open CIL.Safety

/-- The bytes of a BLS12-381 scalar. -/
macro "blsScalarBytes" : term => `(32)

/-- The BLS12-381 scalar field order, `BLS_MODULUS` of EIP-4844, as 32 big-endian bytes. -/
def blsModulusBytes : List (BitVec 8) :=
  [BitVec.ofNat 8 115, BitVec.ofNat 8 237, BitVec.ofNat 8 167, BitVec.ofNat 8 83,
    BitVec.ofNat 8 41, BitVec.ofNat 8 157, BitVec.ofNat 8 125, BitVec.ofNat 8 72,
    BitVec.ofNat 8 51, BitVec.ofNat 8 57, BitVec.ofNat 8 216, BitVec.ofNat 8 8,
    BitVec.ofNat 8 9, BitVec.ofNat 8 161, BitVec.ofNat 8 216, BitVec.ofNat 8 5,
    BitVec.ofNat 8 83, BitVec.ofNat 8 189, BitVec.ofNat 8 164, BitVec.ofNat 8 2,
    BitVec.ofNat 8 255, BitVec.ofNat 8 254, BitVec.ofNat 8 91, BitVec.ofNat 8 254,
    BitVec.ofNat 8 255, BitVec.ofNat 8 255, BitVec.ofNat 8 255, BitVec.ofNat 8 255,
    BitVec.ofNat 8 0, BitVec.ofNat 8 0, BitVec.ofNat 8 0, BitVec.ofNat 8 1]

theorem length_blsModulusBytes : blsModulusBytes.length = blsScalarBytes := rfl

/-- `get_BlsModulusBigEndian` returns a read-only span of `blsScalarBytes` bytes over static data that
    reads back `blsModulusBytes`, keeping the static world. -/
def contract (program : CIL.Program) : MethodContract Unit Reference where
  args _ := []
  results reference := [.bufferSpan ⟨.address reference, blsScalarBytes, 1, false⟩]
  pre _ memory := memory.WellFormed ∧ StaticWorldValid (programStaticDescriptors program) memory
  footprint _ := []
  post _ _ final reference :=
    SpanView.validate ⟨.address reference, blsScalarBytes, 1, false⟩ final = .ok () ∧
      read final reference blsScalarBytes 1 = .ok blsModulusBytes ∧
      StaticWorldValid (programStaticDescriptors program) final

end KzgProof.BlsModulus
