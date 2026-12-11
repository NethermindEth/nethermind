-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Core.Fees.Model
open CIL.Safety
open FeesProof

namespace FeesProof.SaturatingSub

bind_entry entry (initial : Memory) (a b : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 a), .scalar (.i64 b)] from initial allocating formed

def contract : MethodContract (BitVec 64 × BitVec 64) (BitVec 64) where
  args x := [.scalar (.i64 x.1), .scalar (.i64 x.2)]
  results r := [.scalar (.i64 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = saturatingSub x.1 x.2

/-- `UInt64Extensions.SaturatingSub` returns `saturatingSub`, which `saturatingSub_eq` makes
    EthLib's `Uint64.saturatingSub` and `saturatingSub_step` the step of `gasLimitToward`. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨a, b⟩ memory formed
  dsimp only [contract] at formed ⊢
  obtain ⟨_, _, enter⟩ := entry.checked memory a b formed
  have frame := enter.frame []
  by_cases branch : b < a <;>
    cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | (simp only [saturatingSub, branch, ↓reduceIte]; done)
    | (simp only [saturatingSub, branch, ↓reduceIte]; decide)
    | (simp [saturatingSub, branch]; done)
    | (simp only [saturatingSub, branch, ↓reduceIte]; bv_omega)
#print axioms correctness

end FeesProof.SaturatingSub
