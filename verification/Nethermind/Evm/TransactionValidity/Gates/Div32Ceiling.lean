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
import CIL.Safety.CheckedMemoryFacts
open CIL.Safety
open TxValidityProof

set_option maxRecDepth 100000

namespace TxValidityProof.Div32Ceiling

set_option hygiene false in
/-- Steps the store of the `outOfGas` flag, which needs the write into the caller's byte, then
    closes the contract. `current` is the memory before the store, `flag` the stored `int`. -/
local macro "store_flag " current:ident flag:term : tactic => `(tactic| (
  obtain ⟨_, flagWritten⟩ := write_out_byte (value := ($flag : BitVec 32).toNat) valid
    ‹MemoryBelow memory.nextIdentity memory $current› ‹Memory.WellFormed $current›
  cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›)
    [step_stind_narrow_of_write .i1 flagWritten]
  refine ⟨?_, _, rfl, ?_, ?_⟩
  · first
      | exact frameConfined
      | exact ((Confined.ofMemoryBelow ‹MemoryBelow memory.nextIdentity memory $current›
          (Nat.le_refl _) (by assumption)).trans
          (Confined.write_prefix flagWritten (by simp [numberBytes_length]))).then_below
          frameLeaveBelow (by simp [leaveFrame_nextIdentity])
  · simp [div32Ceiling, div32CeilingWords, low, fits]
  · have stored := bytes_after_write flagWritten
    rw [numberBytes_length] at stored
    first
      | rw [ArgumentView.bytes_below frameLeaveBelow _ old, stored]
      | rw [stored]
    simp [div32Ceiling, div32CeilingWords, low, fits, flagByte, numberBytes]
    try decide))

bind_entry entry (initial : Memory) (x : BitVec 64) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 x), .reference (.address r)] from initial allocating formed

/-- The `bool` that `outOfGas` holds, as a byte. -/
def flagByte (flag : Bool) : List (BitVec 8) := [if flag then 1#8 else 0#8]

def contract : MethodContract (BitVec 64 × Reference) (BitVec 64) where
  args x := [.scalar (.i64 x.1), .reference (.address x.2)]
  results w := [.scalar (.i64 w)]
  pre x memory := ValidCall memory [] [⟨x.2, 1⟩]
  footprint x := [(x.2, 1)]
  post x _ final w :=
    w = (div32Ceiling x.1).1 ∧ (⟨x.2, 1⟩ : ArgumentView).bytes final = flagByte (div32Ceiling x.1).2

set_option maxHeartbeats 0 in
/-- `Div32Ceiling(ulong, out bool)` returns the words of `div32Ceiling` and stores its flag in
    `outOfGas`; `div32Ceiling_eq` makes them EthLib's `wordCount` and the `uint` bound. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨x, r⟩ memory valid
  dsimp only [contract] at valid ⊢
  obtain ⟨_, _, enter⟩ := entry.checked memory x r valid.wellFormed
  have frame := enter.frame [(r, 1)]
  have old : r.allocation < memory.nextIdentity := valid.output_bound (output := ⟨r, 1⟩) (by simp)
  by_cases low : x &&& 31#64 ≤ 0#64 <;>
  by_cases fits : div32CeilingWords x ≤ 0xFFFFFFFF#64 <;>
  ( simp only [div32CeilingWords, low, ↓reduceIte] at fits
    cil_contract_steps (snapshots := frame.snapshots) [enter.setup, low, fits]
    first
      | store_flag storedLocal_1 0#32
      | store_flag storedLocal_1 1#32
      | store_flag storedLocal 0#32
      | store_flag storedLocal 1#32 )
#print axioms correctness

/-- The precondition holds for a caller passing a one-byte local. -/
theorem satisfiable : ValidCall (fixtureMemory 1 [[]]) [] [⟨fixtureRef 0, 1⟩] :=
  fixtureMemory_validCall 1 _ _ _

end TxValidityProof.Div32Ceiling
