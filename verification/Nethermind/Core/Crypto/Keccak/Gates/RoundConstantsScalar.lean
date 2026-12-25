-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import Nethermind.Core.Crypto.Keccak.RoundConstants

namespace KeccakProof.RoundConstants
open CIL.Safety

bind_method rcIndex rcBody :=
  "System.ReadOnlySpan`1<System.UInt64> Nethermind.Core.Crypto.KeccakHash::get_RoundConstantsSpan()"

/-- `KeccakHash.RoundConstantsSpan` is leanVM's `keccakRC`, read through the compiled getter. -/
theorem scalar_correctness : (contract Extracted.program).Holds Extracted.program rcIndex := by
  rintro ⟨⟩ memory ⟨formed, world⟩
  have sites := program_static_sites_valid Extracted.program rcIndex rcBody rcIndex.found
  obtain ⟨after, ref, resolved, nextWorld, binding⟩ := staticReference_valid_result _ _ memory formed
    world (sites _ (List.mem_of_getElem? (i := 0) rfl)) (by intro h; cases h)
  have created := createSpan_static 8 [] binding (by decide) (by decide +kernel) (by decide +kernel) 24
    (by decide +kernel)
  have referenceFormed := binding.reference_valid
  cil_contract_steps [rcIndex.found, resolved, created, referenceFormed]
  refine ⟨Confined.ofMemoryBelow (staticReference_preserves_memory_below _ _ _ _ resolved)
      (Nat.le_refl _) (staticReference_nextIdentity_le _ _ _ _ resolved), ref, rfl,
    staticReference_preserves_wellFormed _ _ _ _ formed resolved, nextWorld, ?_⟩
  exact binding.read_of_bytes rfl (by decide +kernel) (by decide +kernel)
#print axioms scalar_correctness

/-- `contract`'s precondition is satisfiable: an empty caller memory, with no static bound yet. -/
theorem pre_satisfiable : (contract Extracted.program).pre () (fixtureMemory 0 []) :=
  ⟨fixtureMemory_wellFormed 0 [], fixtureMemory_staticWorld_compatible 0 [] _⟩
#print axioms pre_satisfiable

end KeccakProof.RoundConstants
