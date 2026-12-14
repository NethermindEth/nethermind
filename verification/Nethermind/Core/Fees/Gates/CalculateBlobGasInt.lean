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

namespace FeesProof.CalculateBlobGasInt

bind_entry entry (initial : Memory) (count : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 count)] from initial allocating formed

bind_entry callee (initial : Memory) (count : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method1 with [.scalar (.i64 count)] from initial allocating formed

/-- The contract of `CalculateBlobGas(ulong)`, method 1 of this extraction. -/
def calleeContract : MethodContract (BitVec 64) (BitVec 64) where
  args count := [.scalar (.i64 count)]
  results gas := [.scalar (.i64 gas)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post count _ _ gas := gas = calculateBlobGas count

/-- `CalculateBlobGas(ulong)` meets `calleeContract` here too. -/
theorem callee_holds : calleeContract.Holds Extracted.program 1 := by
  rintro count memory formed
  dsimp only [calleeContract] at formed ⊢
  obtain ⟨_, enter⟩ := callee.checked memory count formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (unfold calculateBlobGas; congr 1 <;> decide)
    | (simp [calculateBlobGas]; done)

def contract : MethodContract (BitVec 32) (BitVec 64) where
  args count := [.scalar (.i32 count)]
  results gas := [.scalar (.i64 gas)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post count _ _ gas := gas = calculateBlobGasInt count

/-- `BlobGasCalculator.CalculateBlobGas(int)` returns `calculateBlobGasInt`, which
    `calculateBlobGasInt_toNat` makes `GAS_PER_BLOB` times any count that is not negative. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro count memory formed
  dsimp only [contract] at formed ⊢
  obtain ⟨_, enter⟩ := entry.checked memory count formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, callee_holds, calleeContract]
  all_goals first
    | assumption
    | (refine ⟨?_, _, rfl, ?_⟩ <;> first
        | exact Confined.refl _ _
        | exact frameConfined
        | exact lastCall.framed
        | (rw [lastCall.post]; rfl)
        | (simp only [lastCall.post, calculateBlobGasInt]; done)
        | (simp_all [calculateBlobGasInt]; done))
#print axioms correctness

end FeesProof.CalculateBlobGasInt
