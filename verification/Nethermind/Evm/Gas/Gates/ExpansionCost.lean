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
import Nethermind.Evm.Gas.Model
open CIL.Safety
open EvmGasProof

namespace EvmGasProof.ExpansionCost

bind_entry entry (initial : Memory) (activeWords newActiveWords : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 activeWords), .scalar (.i64 newActiveWords)]
    from initial allocating formed

def contract : MethodContract (BitVec 64 × BitVec 64) (BitVec 64) where
  args x := [.scalar (.i64 x.1), .scalar (.i64 x.2)]
  results cost := [.scalar (.i64 cost)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ cost := cost = expansionCost x.1 x.2

/-- `EvmPooledMemory.ExpansionCost` returns `expansionCost`, which `expansionCost_eq` makes EthLib's
    price of the new memory less that of the old one, for at most 2^32 words. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨activeWords, newActiveWords⟩ memory formed
  dsimp only [contract] at formed ⊢
  obtain ⟨_, enter⟩ := entry.checked memory activeWords newActiveWords formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (unfold expansionCost; rfl)
    | (unfold expansionCost; congr <;> decide)
    | (simp [expansionCost]; done)
#print axioms correctness

end EvmGasProof.ExpansionCost
