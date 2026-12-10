-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar.Entry

namespace KeccakProof.KeccakF1600
open CIL.Safety

/-- `AbsorbBlocksScalar(ref state, ref null, 0)`, as `KeccakF1600Scalar` calls it, overwrites the
    200-byte state with leanVM's `keccakF1600` of its 25 little-endian lanes, without fault and
    without writing outside the state (`contract`, in `KeccakF1600Scalar/Frame.lean`). -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

/-- `contract`'s precondition is satisfiable: the all-zero state in a 200-byte caller buffer,
    after the program's one static, the round-constant data, has been bound. -/
theorem pre_satisfiable : ∃ input memory, contract.pre input memory := by
  let zero : LeanVM.Semantics.KeccakState := Vector.replicate 25 0
  let start := fixtureMemory 200 [List.replicate 200 0]
  have formed : start.WellFormed := fixtureMemory_wellFormed 200 _
  have valid : ValidCall start [⟨fixtureRef 0, 200⟩] [⟨fixtureRef 0, 200⟩] :=
    fixtureMemory_validCall 200 _ _ _
  have contents : Contents start (fixtureRef 0) 8 (zero.map UInt64.toBitVec).toList := by
    refine Contents.of_read (alignment := 1) formed (by decide) ?_
    rw [show elementBytes 8 (zero.map UInt64.toBitVec).toList = List.replicate 200 0 by
      decide +kernel]
    rw [show (zero.map UInt64.toBitVec).toList.length = 25 by simp]
    exact fixtureMemory_read_exact 200 [List.replicate 200 0] 0 _ rfl List.length_replicate
  have single : programStaticDescriptors Extracted.program =
      [(programStaticDescriptors Extracted.program)[0]'(by decide)] := by rfl
  obtain ⟨after, reference, resolved, world, -⟩ := staticReference_valid_result _ _ start formed
    (fixtureMemory_staticWorld_compatible 200 _ _)
    (List.mem_of_getElem? (i := 0) (l := programStaticDescriptors Extracted.program) rfl)
    (by decide)
  have below := staticReference_preserves_memory_below _ _ _ _ resolved
  have afterFormed := staticReference_preserves_wellFormed _ _ _ _ formed resolved
  refine ⟨(fixtureRef 0, zero), after, valid.after_memoryBelow below afterFormed,
    fun index x found => (below.read _ (by simp [fixtureRef, Reference.element, start, fixtureMemory])
      8 1).trans (contents index x found), world, ?_⟩
  intro descriptor member
  rw [single, List.mem_singleton] at member
  subst member
  exact KeccakProof.RoundConstants.staticReference_binds rfl resolved
#print axioms pre_satisfiable

end KeccakProof.KeccakF1600
