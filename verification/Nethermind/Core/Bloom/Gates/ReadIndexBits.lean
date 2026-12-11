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

namespace BloomProof.ReadIndexBits

bind_entry entry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r)] from initial allocating formed

/-- `ReadIndexBits(ref byte)` with `r` at the first byte of a hash. -/
def contract : MethodContract Reference (BitVec 64) where
  args r := [.reference (.address r)]
  results v := [.scalar (.i64 v)]
  pre r memory := ValidCall memory [⟨r, digestBytes⟩] []
  footprint _ := []
  post r initial _ v :=
    v = readIndexBits (digestWord ((⟨r, digestBytes⟩ : ArgumentView).bytes initial))

/-- The precondition is satisfiable: eight readable bytes. -/
example : contract.pre (fixtureRef 0) (fixtureMemory digestBytes [[]]) :=
  fixtureMemory_validCall digestBytes _ _ _

/-- `Bloom.ReadIndexBits` returns the first `digestBytes` bytes of the hash as a big-endian word,
    which `index_eq` splits into EthLib's bits of the entry. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro r memory valid
  dsimp only [contract] at valid
  obtain ⟨entered, enter⟩ := entry.checked memory r valid.wellFormed
  have frame := enter.frame []
  have loaded : read memory r digestBytes 1 =
      .ok ((⟨r, digestBytes⟩ : ArgumentView).bytes memory) :=
    valid.input_snapshot ⟨r, digestBytes⟩ (List.mem_singleton_self _)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, loaded]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [readIndexBits, digestWord, ArgumentView.word_eq, List.drop_zero]; done)
    | (simp only [readIndexBits, digestWord, List.take_of_length_le (by simp)]; done)
#print axioms correctness

end BloomProof.ReadIndexBits
