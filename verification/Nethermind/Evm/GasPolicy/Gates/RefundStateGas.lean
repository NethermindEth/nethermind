import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LoopScaffold
import CIL.Safety.AggregateFields
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Evm.GasPolicy.Fields

open CIL.Safety
open GasPolicyProof

set_option maxRecDepth 100000

namespace GasPolicyProof.RefundStateGas

bind_entry entry (initial : Memory) (r : Reference) (amount floor : BitVec 64) (track : Bool)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i64 amount), .scalar (.i64 floor),
    .scalar (.i32 (if track then 1 else 0))] from initial allocating formed

bind_entry spillEntry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method1 with [.reference (.address r)] from initial allocating formed

def spillContract : MethodContract Reference (BitVec 64) where
  args r := [.reference (.address r)]
  results v := [.scalar (.i64 v)]
  pre r memory := ValidCall memory [⟨r, policyBytes⟩] []
  footprint _ := []
  post r initial _ v := v = (Gas.of ⟨r, policyBytes⟩ initial).netSpill

theorem spill_holds : spillContract.Holds Extracted.program 1 := by
  rintro r memory valid
  dsimp only [spillContract] at valid
  obtain ⟨entered, enter⟩ := spillEntry.checked memory r valid.wellFormed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨Confined.refl _ _, _, rfl, ?_⟩
  rfl

def contract : MethodContract (Reference × BitVec 64 × BitVec 64 × Bool) Unit where
  args x := [.reference (.address x.1), .scalar (.i64 x.2.1), .scalar (.i64 x.2.2.1),
    .scalar (.i32 (if x.2.2.2 then 1 else 0))]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final _ :=
    Gas.of ⟨x.1, policyBytes⟩ final = (Gas.of ⟨x.1, policyBytes⟩ initial).refundStateGas x.2.1 x.2.2.1 x.2.2.2

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨r, amount, floor, track⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨h0, h1, h2, entered, enter⟩ := entry.checked memory r amount floor track valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  iterate 8 (all_goals (try (first
    | (split <;> first
        | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [spill_holds, spillContract]
        | cil_contract_steps (snapshots := frame.snapshots) [spill_holds, spillContract])
    | (simp only [show (CIL.IntegerMath.max == CIL.IntegerMath.sign) = false from rfl,
        show (CIL.IntegerMath.min == CIL.IntegerMath.sign) = false from rfl,
        show decide (64 ≤ 32) = false from rfl, Bool.or_false, Bool.false_eq_true, ite_false,
        ite_true]
       cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [spill_holds, spillContract]))))
  all_goals refine ⟨frameConfined, (), rfl, ?_⟩
  all_goals dsimp only [contract]
  all_goals rw [Gas.of_below frameLeaveBelow _ old]
  all_goals have wb := fun {X : Memory} (h : MemoryBelow memory.nextIdentity memory X) o =>
    (⟨r, policyBytes⟩ : ArgumentView).word_below h old o
  · subst ‹track = true›
    have wp0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
    have wp1 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_1
    have wp2 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_2
    have wp3 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_3
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp (disch := assumption) only [wb] at *
    simp only [Gas.of, Gas.refundStateGas, Gas.mk.injEq]
    simp only [wp0, wp1, wp2, wp3, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true, BitVec.toInt_zero]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl
  · simp only [Bool.not_eq_true] at ‹¬track = true›
    subst ‹track = false›
    have wp0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
    have wp1 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_1
    have wp2 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_2
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp (disch := assumption) only [wb] at *
    simp only [Gas.of, Gas.refundStateGas, Gas.mk.injEq]
    simp only [wp0, wp1, wp2, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true, BitVec.toInt_zero]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `RefundStateGas` returns state gas to the reservoir as `Gas.refundStateGas` does. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.RefundStateGas
