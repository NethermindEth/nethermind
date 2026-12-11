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

namespace EvmGasProof.TryReserveChildGasCore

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

bind_entry reserveEntry (initial : Memory) (r : Reference) (cost : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method1 with [.reference (.address r), .scalar (.i64 cost)]
    from initial allocating formed

/-- `TryReserveChildGas(ref, ulong)`, method 1 of this extraction: `Policy.charge`. -/
def reserveContract : MethodContract (Reference × BitVec 64) Bool where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results b := [.scalar (.i32 (if b then 1 else 0))]
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final b := ValidCall final [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩] ∧
    (b, Policy.of ⟨x.1, policyBytes⟩ final) = (Policy.of ⟨x.1, policyBytes⟩ initial).charge x.2

set_option maxHeartbeats 0 in
theorem reserve_holds : reserveContract.Holds Extracted.program 1 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [reserveContract] at valid
  obtain ⟨entered, enter⟩ := reserveEntry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  have atEntry : Policy.of ⟨r, policyBytes⟩ entered = Policy.of ⟨r, policyBytes⟩ memory :=
    Policy.of_below (enterFrame_preserves_caller_memory _ _ _ _ _ enter.setup) _ old
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  all_goals have wb := fun {X Y : Memory} (h : MemoryBelow memory.nextIdentity X Y) o =>
    (⟨r, policyBytes⟩ : ArgumentView).word_below h old o
  all_goals first
    -- `Value` is short of the cost: `UnspentGasBeforeHalt` takes `Value`, then `Value` is cleared.
    | (refine ⟨?_, false, rfl, ?_, ?_⟩
       · first
           | exact frameConfined
           | exact (Confined.write_offset written (by simp [numberBytes])).trans
               (Confined.write_offset written_1 (by simp [numberBytes]))
       · first | exact storedCall | assumption
       have w0 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written
       have w1 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written_1
       simp only [word_zero, word_drop, offset4, offset5, offset6] at *
       try simp (disch := assumption) only [wb] at *
       try rw [Policy.of_below frameLeaveBelow _ old]
       unfold Policy.charge
       rw [if_pos (by
         first
           | assumption
           | (simp only [Policy.of]; assumption)
           | (simp only [Policy.of, BitVec.lt_def, BitVec.le_def] at *; omega))]
       simp only [Policy.of, Prod.mk.injEq, Policy.mk.injEq, true_and]
       simp only [w0, w1, ite_true, ite_false, Nat.reduceEqDiff]
       try simp (disch := assumption) only [wb]
       refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl)
    -- `Value` covers the cost: it is reduced by it.
    | (refine ⟨?_, true, rfl, ?_, ?_⟩
       · first
           | exact frameConfined
           | exact Confined.write_offset written (by simp [numberBytes])
       · first | exact storedCall | assumption
       have w0 := Policy.words_after_write (view := ⟨r, policyBytes⟩) written
       simp only [word_zero, word_drop, offset4, offset5, offset6] at *
       try simp (disch := assumption) only [wb] at *
       try rw [Policy.of_below frameLeaveBelow _ old]
       unfold Policy.charge
       rw [if_neg (by
         first
           | assumption
           | (simp only [Policy.of]; assumption)
           | (simp only [Policy.of, BitVec.lt_def, BitVec.le_def] at *; omega))]
       simp only [Policy.of, Prod.mk.injEq, Policy.mk.injEq, true_and]
       simp only [w0, ite_true, ite_false, Nat.reduceEqDiff]
       try simp (disch := assumption) only [wb]
       refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl)

bind_entry entry (initial : Memory) (r : Reference) (use : Bool) (c : Reference)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i32 (if use then 1 else 0)),
    .reference (.address c)] from initial allocating formed

/-- `TryReserveChildGasCore(ref, bool, out ulong)`: the policy at `x.1`, the 63/64 rule flag, and
    the `childGas` output at `x.2.2`, which shares no byte with the policy. -/
def contract : MethodContract (Reference × Bool × Reference) Bool where
  args x := [.reference (.address x.1), .scalar (.i32 (if x.2.1 then 1 else 0)),
    .reference (.address x.2.2)]
  results b := [.scalar (.i32 (if b then 1 else 0))]
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩, ⟨x.2.2, 8⟩] ∧ Apart x.2.2 x.1
  footprint x := [(x.1, policyBytes), (x.2.2, 8)]
  post x initial final b :=
    (⟨x.2.2, 8⟩ : ArgumentView).word final 0 =
        (tryReserveChildGasCore x.2.1 (Policy.of ⟨x.1, policyBytes⟩ initial)).1 ∧
      (b, Policy.of ⟨x.1, policyBytes⟩ final) = (tryReserveChildGasCore x.2.1 (Policy.of ⟨x.1, policyBytes⟩ initial)).2

/-- The precondition is satisfiable: a policy and a `ulong` in separate allocations. -/
example : contract.pre (fixtureRef 0, true, fixtureRef 1) policyAndWord := apart_satisfiable

set_option maxHeartbeats 0 in
/-- `EthereumGasPolicy.TryReserveChildGasCore(ref, bool, out ulong)` stores `childGas` in its
    output and returns `Policy.charge` of it, which `tryReserveChildGasCore_eq` makes EthLib's
    `createMessageGas` of `Value`, with the 63/64 rule from Tangerine Whistle. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨r, use, c⟩ memory ⟨valid, apart⟩
  dsimp only at valid apart
  obtain ⟨_, entered, enter⟩ := entry.checked memory r use c valid.wellFormed
  have frame := enter.frame [(r, policyBytes), (c, 8)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  have oldOut : c.allocation < memory.nextIdentity :=
    valid.output_bound (output := ⟨c, 8⟩) (by simp)
  have atEntry : Policy.of ⟨r, policyBytes⟩ entered = Policy.of ⟨r, policyBytes⟩ memory :=
    Policy.of_below (enterFrame_preserves_caller_memory _ _ _ _ _ enter.setup) _ old
  cil_contract_steps (snapshots := frame.snapshots)
    [enter.setup, remaining_holds, remainingContract, reserve_holds, reserveContract]
  iterate 8 (all_goals (try (first
    | (split <;> first
        | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›)
            [remaining_holds, remainingContract, reserve_holds, reserveContract]
        | cil_contract_steps (snapshots := frame.snapshots)
            [remaining_holds, remainingContract, reserve_holds, reserveContract])
    | (simp only [show (CIL.IntegerMath.max == CIL.IntegerMath.sign) = false from rfl,
        show (CIL.IntegerMath.min == CIL.IntegerMath.sign) = false from rfl,
        show decide (64 ≤ 32) = false from rfl, Bool.or_false, Bool.false_eq_true, ite_false,
        ite_true]
       cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›)
         [remaining_holds, remainingContract, reserve_holds, reserveContract]))))
  all_goals first
    | subst ‹use = true›
    | (simp only [Bool.not_eq_true] at ‹¬use = true›; subst ‹use = false›)
    | skip
  all_goals
    try (obtain ⟨-, -, remainingValue⟩ := ‹CallResult remainingContract _ _ _ _ _ _›; subst remainingValue)
    obtain ⟨-, callFramed, -, callPost⟩ := ‹CallResult reserveContract _ _ _ _ _ _›
    dsimp only [reserveContract] at callFramed callPost
    have pb := fun {X Y : Memory} (h : MemoryBelow memory.nextIdentity X Y) =>
      Policy.of_below h ⟨r, policyBytes⟩ old
    have kept := word_after_confined (view := ⟨c, 8⟩) callFramed
      (by first | (show c.allocation < _; omega) | (trace_state; fail "bound")) 0 (by simp)
      apart.outside
    have storedWord := word_after_store (target := c) written
    have unmoved := Policy.of_after_write_apart (view := ⟨r, policyBytes⟩) written apart.policy
    refine ⟨frameConfined, _, rfl, ?_, ?_⟩
    · rw [(⟨c, 8⟩ : ArgumentView).word_below frameLeaveBelow oldOut 0, kept, storedWord]
      simp only [tryReserveChildGasCore, childGas, callGasCap_eq, ite_true, ite_false, Bool.false_eq_true]
      try simp (disch := assumption) only [pb] at *
      all_goals first
        | rfl
        | (simp only [Policy.of, word_zero, word_drop] at *; rfl)
        | (simp only [callGasCap, Policy.of, word_zero, word_drop] at *; rfl)
        | (simp_all [callGasCap, Policy.of, word_zero, word_drop])
    · rw [Policy.of_below frameLeaveBelow _ old]
      simp only [tryReserveChildGasCore, childGas, callGasCap_eq, ite_true, ite_false, Bool.false_eq_true]
      rw [callPost, unmoved]
      try simp (disch := assumption) only [pb] at *
      all_goals first
        | rfl
        | (simp only [Policy.of, word_zero, word_drop, byteNumber_numberBytes_word] at *; rfl)
        | (simp only [callGasCap, Policy.of, word_zero, word_drop, byteNumber_numberBytes_word] at *; rfl)
        | (simp_all [callGasCap, Policy.of, word_zero, word_drop, byteNumber_numberBytes_word])
#print axioms correctness

end EvmGasProof.TryReserveChildGasCore
