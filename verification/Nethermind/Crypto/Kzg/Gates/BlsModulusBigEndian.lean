-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import Nethermind.Crypto.Kzg.BlsModulus

namespace KzgProof.BlsModulus
open CIL.Safety

bind_method blsIndex blsBody :=
  "System.ReadOnlySpan`1<System.Byte> Nethermind.Crypto.KzgPolynomialCommitments::get_BlsModulusBigEndian()"

/-- `KzgPolynomialCommitments.BlsModulusBigEndian` is `blsModulusBytes`, read through the compiled
    getter. -/
theorem correctness : (contract Extracted.program).Holds Extracted.program blsIndex := by
  intro _ memory ⟨formed, world⟩
  cil_contract_steps [blsIndex.found]
  exact ⟨Confined.of_memoryBelow staticBelow staticGrown, staticRef, rfl,
    staticSpanValid, staticRead, staticWorld⟩
#print axioms correctness

/-- `contract`'s precondition is satisfiable: an empty caller memory, with no static bound yet. -/
theorem pre_satisfiable : (contract Extracted.program).pre () (fixtureMemory 0 []) :=
  ⟨fixtureMemory_wellFormed 0 [], fixtureMemory_staticWorld_compatible 0 [] _⟩
#print axioms pre_satisfiable

end KzgProof.BlsModulus
