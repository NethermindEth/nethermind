-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LoopScaffold
import CIL.Safety.AggregateFields
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Evm.Gas.Fields
open CIL.Safety
open EvmGasProof

set_option maxRecDepth 100000

namespace EvmGasProof.UpdateGas

bind_entry remainingEntry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method2 with [.reference (.address r)] from initial allocating formed

/-- `GetRemainingGas`, method 2 of this extraction: `Value`. -/
def remainingContract : MethodContract Reference (BitVec 64) where
  args r := [.reference (.address r)]
  results v := [.scalar (.i64 v)]
  pre r memory := ValidCall memory [⟨r, policyBytes⟩] []
  footprint _ := []
  post r initial _ v := v = (Policy.of ⟨r, policyBytes⟩ initial).value

theorem remaining_holds : remainingContract.Holds Extracted.program 2 := by
  rintro r memory valid
  dsimp only [remainingContract] at valid
  obtain ⟨entered, enter⟩ := remainingEntry.checked memory r valid.wellFormed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨Confined.refl _ _, _, rfl, ?_⟩
  first
    | rfl
    | (simp only [Policy.of, word_zero, word_drop]; done)
    | (simp only [Policy.of, ← word_zero]; done)

bind_entry consumeEntry (initial : Memory) (r : Reference) (cost : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method1 with [.reference (.address r), .scalar (.i64 cost)]
    from initial allocating formed

/-- `ConsumeRaw`, method 1 of this extraction: `Value` less the cost, wrapping. -/
def consumeContract : MethodContract (Reference × BitVec 64) Unit where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final _ := ValidCall final [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩] ∧
    Policy.of ⟨x.1, policyBytes⟩ final =
      { Policy.of ⟨x.1, policyBytes⟩ initial with value := (Policy.of ⟨x.1, policyBytes⟩ initial).value - x.2 }

set_option maxHeartbeats 0 in
theorem consume_holds : consumeContract.Holds Extracted.program 1 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [consumeContract] at valid
  obtain ⟨entered, enter⟩ := consumeEntry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  have atEntry : Policy.of ⟨r, policyBytes⟩ entered = Policy.of ⟨r, policyBytes⟩ memory :=
    Policy.of_below (enterFrame_preserves_caller_memory _ _ _ _ _ enter.setup) _ old
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  have wb := fun {X Y : Memory} (h : MemoryBelow memory.nextIdentity X Y) o =>
    (⟨r, policyBytes⟩ : ArgumentView).word_below h old o
  refine ⟨?_, (), rfl, ?_, ?_⟩
  · first
      | exact frameConfined
      | exact Confined.write_offset written (by simp [numberBytes])
  · first | exact storedCall | assumption
  have w0 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  try simp (disch := assumption) only [wb] at *
  try rw [Policy.of_below frameLeaveBelow _ old]
  simp only [Policy.of, Policy.mk.injEq]
  simp only [w0, ite_true, ite_false, Nat.reduceEqDiff]
  try simp (disch := assumption) only [wb]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

bind_entry entry (initial : Memory) (r : Reference) (cost : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i64 cost)]
    from initial allocating formed

/-- `UpdateGas(ref, ulong)`: `Policy.charge` of the cost. -/
def contract : MethodContract (Reference × BitVec 64) Bool where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results b := [.scalar (.i32 (if b then 1 else 0))]
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final b :=
    (b, Policy.of ⟨x.1, policyBytes⟩ final) = (Policy.of ⟨x.1, policyBytes⟩ initial).charge x.2

/-- The precondition is satisfiable. -/
example : contract.pre (fixtureRef 0, 3#64) policyAndWord := policy_satisfiable

set_option maxHeartbeats 0 in
/-- `EthereumGasPolicy.UpdateGas(ref, ulong)` is `Policy.charge`: when `Value` covers the cost it
    takes the cost from `Value` and returns true; otherwise it moves `Value` to
    `UnspentGasBeforeHalt`, clears `Value` and returns false. `charge_eq` states the arithmetic. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨entered, enter⟩ := entry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  have atEntry : Policy.of ⟨r, policyBytes⟩ entered = Policy.of ⟨r, policyBytes⟩ memory :=
    Policy.of_below (enterFrame_preserves_caller_memory _ _ _ _ _ enter.setup) _ old
  cil_contract_steps (snapshots := frame.snapshots)
    [enter.setup, remaining_holds, remainingContract, consume_holds, consumeContract]
  iterate 8 (all_goals (try (first
    | (split <;> first
        | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [remaining_holds, remainingContract, consume_holds, consumeContract]
        | cil_contract_steps (snapshots := frame.snapshots) [remaining_holds, remainingContract, consume_holds, consumeContract]
        | cil_contract_steps (snapshots := LocalSnapshots.empty _ _) [remaining_holds, remainingContract, consume_holds, consumeContract])
    | (simp only [show (CIL.IntegerMath.max == CIL.IntegerMath.sign) = false from rfl,
        show (CIL.IntegerMath.min == CIL.IntegerMath.sign) = false from rfl,
        show decide (64 ≤ 32) = false from rfl, Bool.or_false, Bool.false_eq_true, ite_false,
        ite_true]
       cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [remaining_holds, remainingContract, consume_holds, consumeContract]))))
  -- Without locals, stepping past the first call needs its empty footprint and the called memory
  -- stated outright.
  all_goals (try have calledFormed := lastCall.wellFormed (by first | assumption | exact valid.wellFormed))
  all_goals obtain ⟨-, remainingFramed, remainingValue⟩ := ‹CallResult remainingContract _ _ _ _ _ _›
  all_goals subst remainingValue
  all_goals have calledFramed : Confined [] memory _ := remainingFramed
  all_goals (try have calledValid := valid.after_confined calledFramed calledFormed (by simp))
  all_goals (try (first
    | cil_contract_steps (snapshots := frame.snapshots) [calledFormed, calledFramed, calledValid,
        consume_holds, consumeContract]
    | cil_contract_steps (snapshots := LocalSnapshots.empty _ _) [calledFormed, calledFramed,
        calledValid, consume_holds, consumeContract]))
  all_goals have unchanged := Policy.of_after_confined_nil calledFramed (view := ⟨r, policyBytes⟩) old
  all_goals have kept := fun o (inside : o + 8 ≤ policyBytes) =>
    word_after_confined calledFramed (view := ⟨r, policyBytes⟩) old o inside (fun _ _ => by simp)
  all_goals first
    -- `Value` is short of the cost: `UnspentGasBeforeHalt` takes `Value`, then `Value` is cleared.
    | (refine ⟨?_, false, rfl, ?_⟩
       · first
           | exact frameConfined
           | exact (calledFramed.widen (by simp)).trans
               ((Confined.write_offset written (by simp [numberBytes])).trans
                 (Confined.write_offset written_1 (by simp [numberBytes])))
       have w0 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written
       have w1 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written_1
       simp only [word_zero, word_drop, offset4, offset5, offset6] at *
       try simp (disch := omega) only [kept] at *
       try rw [Policy.of_below frameLeaveBelow _ old]
       unfold Policy.charge
       rw [if_pos (by
         first
           | assumption
           | (simp only [Policy.of]; assumption)
           | (simp_all only [Policy.of, BitVec.lt_def, BitVec.le_def]; omega))]
       simp only [Policy.of, Prod.mk.injEq, Policy.mk.injEq, true_and]
       simp only [w0, w1, ite_true, ite_false, Nat.reduceEqDiff]
       try simp (disch := omega) only [kept]
       refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl)
    -- `Value` covers the cost: `ConsumeRaw` takes it.
    | (obtain ⟨-, consumeFramed, -, callPost⟩ := ‹CallResult consumeContract _ _ _ _ _ _›
       refine ⟨?_, true, rfl, ?_⟩
       · exact (calledFramed.widen (by simp)).trans consumeFramed
       rw [callPost, unchanged]
       unfold Policy.charge
       rw [if_neg (by
         first
           | assumption
           | (simp_all only [Policy.of, BitVec.lt_def, BitVec.le_def]; omega))])
    | (trace_state; fail "stuck")
#print axioms correctness

end EvmGasProof.UpdateGas
