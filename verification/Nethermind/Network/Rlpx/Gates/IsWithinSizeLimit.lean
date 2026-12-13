-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Network.Rlpx.Frame
open CIL.Safety
open RlpxProof
set_option maxRecDepth 100000

namespace RlpxProof.IsWithinSizeLimit

def contract : MethodContract (BitVec 32) (BitVec 32) where
  args length := [.scalar (.i32 length)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post length _ _ r := r = isWithinSizeLimit length

bind_entry entry (initial : Memory) (length : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 length)] from initial allocating formed

/-- `SnappyDecoder.IsWithinSizeLimit` returns `isWithinSizeLimit`: 1 exactly when the length, as an
    `int`, is at most 16 MiB (`isWithinSizeLimit_eq`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  intro length memory formed
  obtain ⟨entered, enter⟩ := entry.checked memory length formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  -- The method has no home, so the caller's memory comes back unchanged.
  all_goals refine ⟨Confined.refl [] memory, _, rfl, ?_⟩
  all_goals try (show _ = isWithinSizeLimit _; rw [isWithinSizeLimit_eq])
  all_goals try simp only [BitVec.slt_iff_toInt_lt, BitVec.sle_iff_toInt_le, BitVec.toInt_ofNat,
    Int.reduceBmod, Nat.reducePow, Nat.reduceMod] at *
  all_goals (try split) <;> (try split) <;> first
    | rfl
    | omega
    | (simp_all; done)
    | (exfalso; omega)
#print axioms correctness

end RlpxProof.IsWithinSizeLimit
