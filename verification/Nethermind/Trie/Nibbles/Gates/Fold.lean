-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.EntryBinding
import CIL.Safety.LocalSnapshotSteps
import CIL.Safety.FixtureMemory
import Nethermind.Trie.Nibbles.Model
open CIL.Safety
open NibblesProof

namespace NibblesProof.Fold

bind_entry entry (initial : Memory) (x : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 x)] from initial allocating formed

/-- `Nibbles.Fold(ulong)`: `fold_spread` and `spread_fold` make it the inverse of `Spread` on words of nibbles. -/
def contract : MethodContract (BitVec 64) (BitVec 32) where
  args x := [.scalar (.i64 x)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = fold x

/-- The precondition is satisfiable: any well-formed memory. -/
example : contract.pre 0 (fixtureMemory 1 []) := fixtureMemory_wellFormed _ _

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro x memory formed
  dsimp only [contract] at formed
  obtain ⟨entered, enter⟩ := entry.checked memory x formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [fold]; done)
    | (apply BitVec.eq_of_toNat_eq; simp [fold]; done)
#print axioms correctness

end NibblesProof.Fold
