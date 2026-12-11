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
import CIL.Safety.FixtureMemory
import Nethermind.Evm.TransactionValidity.Model
import Nethermind.Evm.TransactionValidity.Memory
open CIL.Safety
open TxValidityProof

set_option maxRecDepth 100000

namespace TxValidityProof.IntrinsicGasConstructor

bind_entry entry (initial : Memory) (r : Reference) (standard floor : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i64 standard), .scalar (.i64 floor)]
    from initial allocating formed

/-- The constructor of `EthereumIntrinsicGas`, over its three `ulong` fields: `Standard` at 0,
    `FloorGas` at 8 and `MinimalGas` at 16. -/
def contract : MethodContract (Reference × BitVec 64 × BitVec 64) Unit where
  args x := [.reference (.address x.1), .scalar (.i64 x.2.1), .scalar (.i64 x.2.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, 24⟩] [⟨x.1, 24⟩]
  footprint x := [(x.1, 24)]
  post x _ final _ :=
    let view : ArgumentView := ⟨x.1, 24⟩
    view.word final 0 = x.2.1 ∧ view.word final 8 = x.2.2 ∧
      view.word final 16 = BitVec.ofNat 64 (max x.2.1.toNat x.2.2.toNat)

set_option maxHeartbeats 0 in
/-- `new EthereumIntrinsicGas(standard, floor)` stores both and `MinimalGas = max standard floor`,
    the least gas limit of EIP-7623 (`minimumGas_pectra`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨r, standard, floor⟩ memory valid
  dsimp only [contract] at valid ⊢
  obtain ⟨_, enter⟩ := entry.checked memory r standard floor valid.wellFormed
  have frame := enter.frame [(r, 24)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 24⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  -- `Math.Max` returns its `ulong` result through a width test the stepper leaves unreduced.
  simp (config := { decide := true }) only [Bool.false_eq_true, ↓reduceIte]
  first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) []
  refine ⟨?_, (), rfl, ?_⟩
  · first
      | exact frameConfined
      | exact ((Confined.write_offset (total := 24) written (by simp [numberBytes_length])).trans
          (Confined.write_offset (total := 24) written_1 (by simp [numberBytes_length]))).trans
          (Confined.write_offset (total := 24) written_2 (by simp [numberBytes_length]))
      | exact (((Confined.write_offset (total := 24) written (by simp [numberBytes_length])).trans
          (Confined.write_offset (total := 24) written_1 (by simp [numberBytes_length]))).trans
          (Confined.write_offset (total := 24) written_2 (by simp [numberBytes_length]))).then_below
          frameLeaveBelow (by simp [leaveFrame_nextIdentity])
  have w2 := word_after_write (view := ⟨r, 24⟩) (at' := 16) written_2
  have w1 := word_after_write (view := ⟨r, 24⟩) (at' := 8) written_1
  have w0 := word_after_write (view := ⟨r, 24⟩) (at' := 0) written
  try simp only [ArgumentView.word_below frameLeaveBelow _ old]
  refine ⟨?_, ?_, ?_⟩
  · rw [w2 0 (by simp) (by omega), w1 0 (by simp) (by omega), w0 0 (by simp) (by omega)]
    first | rfl | simp
  · rw [w2 8 (by simp) (by omega), w1 8 (by simp) (by omega)]
    first | rfl | simp
  · rw [w2 16 (by simp) (by omega), if_pos rfl]
    first
      | rfl
      | rw [show max (standard.toNat : Int) floor.toNat =
          ((max standard.toNat floor.toNat : Nat) : Int) by omega, BitVec.ofInt_natCast]
      | (apply BitVec.eq_of_toNat_eq; simp; omega)
#print axioms correctness

/-- The precondition holds for a caller passing a 24-byte struct. -/
theorem satisfiable : ValidCall (fixtureMemory 24 [[]]) [⟨fixtureRef 0, 24⟩] [⟨fixtureRef 0, 24⟩] :=
  fixtureMemory_validCall 24 _ _ _

end TxValidityProof.IntrinsicGasConstructor
