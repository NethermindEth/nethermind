-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.EntryBinding
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.FixtureMemory
import Nethermind.Trie.Node.Model
open CIL.Safety
open TrieNodeProof

namespace TrieNodeProof.CanonicalChildRlpLength

bind_entry entry (initial : Memory) (byte : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 byte)] from initial allocating formed

/-- `TrieNodeDecoder.CanonicalChildRlpLength(int)`: `held_reference` makes the result the length of
    the bytes a parent writes for a child whose first byte is the argument. -/
def contract : MethodContract (BitVec 32) (BitVec 32) where
  args byte := [.scalar (.i32 byte)]
  results length := [.scalar (.i32 length)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post byte _ _ length := length = canonicalChildLength byte

/-- The precondition is satisfiable: any well-formed memory. -/
example : contract.pre 0 (fixtureMemory 1 []) := fixtureMemory_wellFormed _ _

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro byte memory formed
  dsimp only [contract] at formed
  obtain ⟨_, enter⟩ := entry.checked memory byte formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [canonicalChildLength]; done)
    | (unfold canonicalChildLength; congr 1 <;> first | rfl | decide | (congr 1; decide))
    | (simp [canonicalChildLength]; done)
#print axioms correctness

end TrieNodeProof.CanonicalChildRlpLength
