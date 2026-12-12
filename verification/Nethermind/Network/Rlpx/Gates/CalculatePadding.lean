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

namespace RlpxProof.CalculatePadding

def contract : MethodContract (BitVec 32) (BitVec 32) where
  args size := [.scalar (.i32 size)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post size _ _ r := r = calculatePadding size

bind_entry entry (initial : Memory) (size : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 size)] from initial allocating formed

/-- `Frame.CalculatePadding` returns `calculatePadding`, which for a size that is not negative is
    the gap to the next multiple of 16 (`calculatePadding_ofNat`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  intro size memory formed
  obtain ⟨entered, enter⟩ := entry.checked memory size formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  -- The method has no home, so the caller's memory comes back unchanged.
  all_goals refine ⟨Confined.refl [] memory, _, rfl, ?_⟩
  all_goals try (show _ = calculatePadding _; unfold calculatePadding blockRemainder)
  all_goals try simp only [BitVec.toInt_ofNat, Int.reduceBmod, Nat.reducePow, BitVec.ofNat_eq_ofNat]
    at *
  -- Each branch of the IL meets the branch of `calculatePadding` with the same test; the other is
  -- contradictory.
  all_goals (try split) <;> first
    | rfl
    | (simp_all; done)
    | (exfalso; simp_all; done)
    | bv_omega
    | omega
#print axioms correctness

end RlpxProof.CalculatePadding
