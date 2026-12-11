-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Core.Crypto.Keccak.Gates.AbsorbBlocksScalar.Absorb

open KeccakProof.KeccakF1600

namespace KeccakProof.Absorb
open CIL.Safety

/-- `AbsorbBlocksScalar(ref state, ref input, n)` for `0 < n < 2^31` absorbs the `n` 136-byte
    blocks at `input` into the 200-byte state exactly as leanVM's Keccak sponge does
    (`KeccakProof.Sponge.absorbBlocks`: XOR each block's 17 little-endian lanes, then
    `keccakF1600`), without fault and without writing outside the state (`absorbContract`, in
    `AbsorbBlocksScalar/Absorb.lean`). -/
theorem absorb_correctness : absorbContract.Holds Extracted.program 0 := absorbHolds
#print axioms absorb_correctness

/-- `absorbContract`'s precondition is satisfiable: one zero block in its own buffer, absorbed into
    the all-zero state in a 200-byte buffer, with the round-constant static bound. -/
theorem pre_satisfiable : ∃ input memory, absorbContract.pre input memory := by
  let zero : LeanVM.Semantics.KeccakState := Vector.replicate 25 0
  let start := fixtureMemory 200 [List.replicate 200 0, List.replicate 200 0]
  have formed : start.WellFormed := fixtureMemory_wellFormed 200 _
  have valid : ValidCall start [⟨fixtureRef 0, 200⟩] [⟨fixtureRef 0, 200⟩] :=
    fixtureMemory_validCall 200 _ _ _
  have block : ValidCall start [⟨fixtureRef 1, 136 * 1⟩] [] := fixtureMemory_validCall 200 _ _ _
  have contents : Contents start (fixtureRef 0) 8 (zero.map UInt64.toBitVec).toList := by
    refine Contents.of_read (alignment := 1) formed (by decide) ?_
    rw [show elementBytes 8 (zero.map UInt64.toBitVec).toList = List.replicate 200 0 by
      decide +kernel]
    rw [show (zero.map UInt64.toBitVec).toList.length = 25 by simp]
    exact fixtureMemory_read_exact 200 [List.replicate 200 0, List.replicate 200 0] 0 _ rfl
      List.length_replicate
  have endForm : form start (blockAt (fixtureRef 1) 1) = .ok (blockAt (fixtureRef 1) 1) := rfl
  have single : programStaticDescriptors Extracted.program =
      [(programStaticDescriptors Extracted.program)[0]'(by decide)] := by rfl
  obtain ⟨after, reference, resolved, world, -⟩ := staticReference_valid_result _ _ start formed
    (fixtureMemory_staticWorld_compatible 200 _ _)
    (List.mem_of_getElem? (i := 0) (l := programStaticDescriptors Extracted.program) rfl)
    (by decide)
  have below := staticReference_preserves_memory_below _ _ _ _ resolved
  have afterFormed := staticReference_preserves_wellFormed _ _ _ _ formed resolved
  refine ⟨(fixtureRef 0, fixtureRef 1, 1, zero), after, by decide, by decide,
    valid.after_memoryBelow below afterFormed,
    fun index x found => (below.read _ (by simp [fixtureRef, Reference.element, start, fixtureMemory])
      8 1).trans (contents index x found),
    block.after_memoryBelow below afterFormed, Or.inl (by decide),
    (below.form _ (by decide)).trans endForm, world, ?_⟩
  intro descriptor member
  rw [single, List.mem_singleton] at member
  subst member
  exact KeccakProof.RoundConstants.staticReference_binds rfl resolved
#print axioms pre_satisfiable

end KeccakProof.Absorb
