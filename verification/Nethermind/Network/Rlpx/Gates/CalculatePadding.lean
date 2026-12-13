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
  -- `size % 16`: the divisor is neither zero nor -1, so `rem` gives the truncated remainder.
  have remainder : CIL.divideValues true true (.i32 size) (.i32 16#32) =
      .ok (.i32 (blockRemainder size)) := by
    first
      | (simp [CIL.divideValues, CIL.divideBits, blockRemainder]; done)
      | (simp [CIL.divideValues, CIL.divideBits, blockRemainder]; rfl)
      | (simp only [CIL.divideValues, CIL.divideBits, blockRemainder,
          show (16#32 : BitVec 32) ≠ 0 by decide, if_false]; rfl)
  -- The IL's `ldc.i4.s 16` is the literal `16`, not `16#32`.
  have remainder' : CIL.divideValues true true (.i32 size) (.i32 16) =
      .ok (.i32 (blockRemainder size)) := remainder
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, remainder, remainder']
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [remainder, remainder']
    | cil_contract_steps (snapshots := frame.snapshots) [remainder, remainder'])))
  -- The method has no home, so the caller's memory comes back unchanged.
  all_goals refine ⟨Confined.refl [] memory, _, rfl, ?_⟩
  all_goals try (show _ = calculatePadding _; unfold calculatePadding)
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
