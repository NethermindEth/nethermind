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

namespace TrieNodeProof.IsEmbeddedChild

bind_entry entry (initial : Memory) (byte : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 byte)] from initial allocating formed

/-- `SecuredTrieNodeValidator.IsEmbeddedChild(nint)`: `embeddedChild_byte` makes the result `1`
    exactly on the first byte of a list shorter than a hash. -/
def contract : MethodContract (BitVec 64) (BitVec 32) where
  args byte := [.scalar (.i64 byte)]
  results embedded := [.scalar (.i32 embedded)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post byte _ _ embedded := embedded = embeddedChild byte

/-- The precondition is satisfiable: any well-formed memory. -/
example : contract.pre 0 (fixtureMemory 1 []) := fixtureMemory_wellFormed _ _

theorem correctness : contract.Holds Extracted.program 0 := by
  have offset : (BitVec.ofInt 32 192).signExtend 64 = 0xC0#64 := by decide
  have bound : (BitVec.ofInt 32 31).signExtend 64 = 31#64 := by decide
  have offset' : (192#32).signExtend 64 = 0xC0#64 := by decide
  have bound' : (31#32).signExtend 64 = 31#64 := by decide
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
    | (simp only [embeddedChild, offset, bound, offset', bound']; done)
    | (simp [embeddedChild, offset, bound, offset', bound']; done)
#print axioms correctness

end TrieNodeProof.IsEmbeddedChild
