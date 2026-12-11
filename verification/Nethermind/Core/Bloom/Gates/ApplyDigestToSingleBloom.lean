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
import CIL.Safety.BufferContents
import CIL.Safety.CheckedMemoryFacts
import CIL.Safety.FixtureMemory
import Nethermind.Core.Bloom.Model
open CIL.Safety
open BloomProof

set_option maxRecDepth 100000

namespace BloomProof.ApplyDigestToSingleBloom

bind_entry entry (initial : Memory) (word : BitVec 64) (base : Reference)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 word), .reference (.address base)]
    from initial allocating formed

/-- `ApplyDigestToSingleBloom(ulong, ref byte)`, with `x.2` at the first byte of a filter. -/
def contract : MethodContract (BitVec 64 × Reference) Unit where
  args x := [.scalar (.i64 x.1), .reference (.address x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.2, bloomBytes⟩] [⟨x.2, bloomBytes⟩]
  footprint x := [(x.2, bloomBytes)]
  post x initial final _ := (⟨x.2, bloomBytes⟩ : ArgumentView).bytes final =
    applyDigest x.1 ((⟨x.2, bloomBytes⟩ : ArgumentView).bytes initial)

/-- The precondition is satisfiable: one filter. -/
example : contract.pre (0, fixtureRef 0) (fixtureMemory bloomBytes [[]]) :=
  fixtureMemory_validCall bloomBytes _ _ _

set_option maxHeartbeats 0 in
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨word, base⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨entered, enter⟩ := entry.checked memory word base valid.wellFormed
  have frame := enter.frame [(base, bloomBytes)]
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, (), rfl, ?_⟩
  all_goals fail "probe"
#print axioms correctness

end BloomProof.ApplyDigestToSingleBloom
