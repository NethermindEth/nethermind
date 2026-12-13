-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.EntryBinding
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.FixtureMemory
import Nethermind.Core.Bloom.Model
open CIL.Safety
open BloomProof

namespace BloomProof.Index1

bind_entry entry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r)] from initial allocating formed

/-- `BloomExtract.Index1`, with `r` at the extract: its one `ulong`, `indexes`. -/
def contract : MethodContract Reference (BitVec 32) where
  args r := [.reference (.address r)]
  results v := [.scalar (.i32 v)]
  pre r memory := ValidCall memory [⟨r, extractBytes⟩] []
  footprint _ := []
  post r initial _ v := v = index ((⟨r, extractBytes⟩ : ArgumentView).word initial 0) 48

/-- The precondition is satisfiable: one readable extract. -/
example : contract.pre (fixtureRef 0) (fixtureMemory extractBytes [[]]) :=
  fixtureMemory_validCall extractBytes _ _ _

/-- `BloomExtract.Index1` returns `index indexes 48`, which `index_eq` makes the bit
    `2047 - m(x, 0)` of EthLib's `Bloom.bits` when `indexes` is `ReadIndexBits` of the hash. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro r memory valid
  dsimp only [contract] at valid
  obtain ⟨entered, enter⟩ := entry.checked memory r valid.wellFormed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [index, ArgumentView.word_eq, List.drop_zero]; done)
    | (rw [ArgumentView.word_eq, List.drop_zero]; rfl)
    | (rw [ArgumentView.word_eq, List.drop_zero]; simp only [index]; done)
#print axioms correctness

end BloomProof.Index1
