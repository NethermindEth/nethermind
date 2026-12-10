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
import Nethermind.Evm.TransactionValidity.Model
open CIL.Safety
open TxValidityProof

namespace TxValidityProof.GetRecoveryId

bind_entry entry (initial : Memory) (v : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 v)] from initial allocating formed

def contract : MethodContract (BitVec 64) (BitVec 32) where
  args v := [.scalar (.i64 v)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post v _ _ r := r = recoveryId v

/-- `Signature.GetRecoveryId` returns `recoveryId`, which `recoveryId_legacy` and
    `recoveryId_parity` relate to EthLib's recovery ids. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro v memory formed
  dsimp only [contract] at formed ⊢
  have enter := entry.checked memory v formed
  repeat (cases enter with | intro _ enter => skip)
  have frame := enter.frame []
  by_cases branch : v ≤ 28#64 <;>
    cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch]
  all_goals exact ⟨frameConfined, _, rfl, by simp [recoveryId, branch]⟩
#print axioms correctness

end TxValidityProof.GetRecoveryId
