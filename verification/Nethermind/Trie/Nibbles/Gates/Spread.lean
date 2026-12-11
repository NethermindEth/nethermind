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

namespace NibblesProof.Spread

bind_entry entry (initial : Memory) (x : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 x)] from initial allocating formed

/-- `Nibbles.Spread(uint)`: `spread_nibbles` makes the result EthLib's `bytesToNibbleList` of the four bytes. -/
def contract : MethodContract (BitVec 32) (BitVec 64) where
  args x := [.scalar (.i32 x)]
  results r := [.scalar (.i64 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = spread x

/-- The precondition is satisfiable: any well-formed memory. -/
example : contract.pre 0 (fixtureMemory 1 []) := fixtureMemory_wellFormed _ _

theorem correctness : contract.Holds Extracted.program 0 := by
  rintro x memory formed
  dsimp only [contract] at formed
  obtain ⟨home, entered, enter⟩ := entry.checked memory x formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (simp only [spread]; done)
    | (apply BitVec.eq_of_toNat_eq; simp [spread]; done)
#print axioms correctness

end NibblesProof.Spread
