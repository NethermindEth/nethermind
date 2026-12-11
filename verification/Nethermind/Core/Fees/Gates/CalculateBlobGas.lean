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

namespace FeesProof.CalculateBlobGas

bind_entry entry (initial : Memory) (count : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 count)] from initial allocating formed

def contract : MethodContract (BitVec 64) (BitVec 64) where
  args count := [.scalar (.i64 count)]
  results gas := [.scalar (.i64 gas)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post count _ _ gas := gas = calculateBlobGas count

/-- `BlobGasCalculator.CalculateBlobGas(ulong)` returns `calculateBlobGas`, which
    `calculateBlobGas_toNat` makes `GAS_PER_BLOB` times the count modulo 2^64, and
    `calculateBlobGas_blob` EthLib's `calculateTotalBlobGas` below 2^47 blobs. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro count memory formed
  dsimp only [contract] at formed ⊢
  obtain ⟨_, enter⟩ := entry.checked memory count formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  all_goals refine ⟨?_, _, rfl, ?_⟩
  all_goals first
    | exact Confined.refl _ _
    | exact frameConfined
    | rfl
    | (unfold calculateBlobGas; congr 1 <;> decide)
    | (simp [calculateBlobGas]; done)
#print axioms correctness

end FeesProof.CalculateBlobGas
