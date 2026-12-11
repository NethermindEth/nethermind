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
  obtain ⟨_, enter⟩ := entry.checked memory v formed
  have frame := enter.frame []
  by_cases branch : v ≤ 28#64 <;>
    cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | exact .ofMemoryBelow enter.entryMemory.kept (Nat.le_refl _) enter.entryMemory.grown
    | exact (Confined.ofMemoryBelow enter.entryMemory.kept (Nat.le_refl _)
        enter.entryMemory.grown).after_leaveFrame (by simp [entry.frame])
    | exact (Confined.ofMemoryBelow enter.entryMemory.kept (Nat.le_refl _)
        enter.entryMemory.grown).after_leaveFrame (fun _ member => by simp_all)
    | (simp only [recoveryId, branch, ↓reduceIte, CIL.NarrowKind.extend]; bv_omega)
    | (simp only [recoveryId, branch, ↓reduceIte, CIL.NarrowKind.extend]
       apply BitVec.eq_of_toNat_eq
       simp only [BitVec.toNat_setWidth]
       omega)
    | done
#print axioms correctness

end TxValidityProof.GetRecoveryId
