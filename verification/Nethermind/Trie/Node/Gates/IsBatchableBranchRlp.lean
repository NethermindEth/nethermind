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

namespace TrieNodeProof.IsBatchableBranchRlp

bind_entry entry (initial : Memory) (length : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 length)] from initial allocating formed

/-- `TrieNode.IsBatchableBranchRlp(int)`: `batchable_iff_hashed` makes the result `1`, up to
    `maxBatchableLength` bytes, exactly when EthLib holds a node with an encoding of that length
    by hash. -/
def contract : MethodContract (BitVec 32) (BitVec 32) where
  args length := [.scalar (.i32 length)]
  results batched := [.scalar (.i32 batched)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post length _ _ batched := batched = batchable length

/-- The precondition is satisfiable: any well-formed memory. -/
example : contract.pre 0 (fixtureMemory 1 []) := fixtureMemory_wellFormed _ _

theorem correctness : contract.Holds Extracted.program 0 := by
  have low : (BitVec.ofInt 32 32).toInt = 32 := by decide
  have low' : (32#32).toInt = 32 := by decide
  have high : (BitVec.ofInt 32 543).toInt = 543 := by decide
  have high' : (543#32).toInt = 543 := by decide
  have zero : BitVec.ofInt 32 0 = 0#32 := by decide
  rintro length memory formed
  dsimp only [contract] at formed
  obtain ⟨_, enter⟩ := entry.checked memory length formed
  have frame := enter.frame []
  by_cases small : length.toInt < 32 <;>
    cil_contract_steps (snapshots := frame.snapshots) [enter.setup, small, low, low', high, high']
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals try dsimp only [contract]
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [batchable, small, ↓reduceIte]; done)
    | (unfold batchable; rw [if_pos small]; decide)
    | (simp only [batchable, small, ↓reduceIte, low, low', high, high', zero]; done)
    | (simp [batchable, small, low, low', high, high', zero]; done)
    | (rw [batchable_eq]
       by_cases large : 543 < length.toInt <;>
         simp_all +decide [low, low', high, high', zero] <;> omega)
#print axioms correctness

end TrieNodeProof.IsBatchableBranchRlp
