-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Evm.Precompiles.ECRecover.RecoveryId
open CIL.Safety
open ECRecoverProof
set_option maxRecDepth 100000

namespace ECRecoverProof.GetRecoveryId

def contract : MethodContract (BitVec 64) (BitVec 32) where
  args v := [.scalar (.i64 v)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post v _ _ r := r = getRecoveryId v

bind_entry entry (initial : Memory) (v : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 v)] from initial allocating formed

/-- `Signature.GetRecoveryId` returns `getRecoveryId`, which is `v - 27` for the `v` of 27 or 28
    that ECRECOVER passes (`getRecoveryId_toNat`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  intro v memory formed
  obtain ⟨entered, enter⟩ := entry.checked memory v formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  -- The method has no home, so the caller's memory comes back unchanged.
  all_goals refine ⟨Confined.refl [] memory, _, rfl, ?_⟩
  all_goals try (show _ = getRecoveryId _; unfold getRecoveryId)
  all_goals try simp only [BitVec.lt_def, BitVec.le_def, BitVec.not_le, BitVec.not_lt,
    BitVec.toNat_ofNat, Nat.reducePow, Nat.reduceMod] at *
  -- Each branch of the IL meets the branch of `getRecoveryId` with the same test; the other is
  -- contradictory.
  -- The IL's return narrows to a byte again (`NarrowKind.unsigned8.extend`), which changes nothing.
  all_goals (try split) <;> (try simp only [CIL.NarrowKind.extend]) <;> first
    | rfl
    | omega
    | bv_omega
    | (apply BitVec.eq_of_toNat_eq; simp; omega)
    | (simp_all; done)
#print axioms correctness

end ECRecoverProof.GetRecoveryId
