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
  pre r memory := ValidCall memory [⟨r, 56⟩] []
  footprint _ := []
  post r initial _ v := v = (Gas.of ⟨r, 56⟩ initial).netSpill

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
  pre x memory := ValidCall memory [⟨x.1, 56⟩] [⟨x.1, 56⟩]
  footprint x := [(x.1, 56)]
  post x initial final _ :=
    Gas.of ⟨x.1, 56⟩ final = (Gas.of ⟨x.1, 56⟩ initial).refundStateGas x.2.1 x.2.2.1 x.2.2.2

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨r, amount, floor, track⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨h0, h1, h2, entered, enter⟩ := entry.checked memory r amount floor track valid.wellFormed
  have frame := enter.frame [(r, 56)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 56⟩) (by simp)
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
    (⟨r, 56⟩ : ArgumentView).word_below h old o
  · subst ‹track = true›
    have wp0 := word_after_write (view := ⟨r, 56⟩) written
    have wp0_0 := wp0 0 (by simp) (by omega)
    have wp0_8 := wp0 8 (by simp) (by omega)
    have wp0_16 := wp0 16 (by simp) (by omega)
    have wp0_24 := wp0 24 (by simp) (by omega)
    have wp0_32 := wp0 32 (by simp) (by omega)
    have wp0_40 := wp0 40 (by simp) (by omega)
    have wp1 := word_after_write (view := ⟨r, 56⟩) written_1
    have wp1_0 := wp1 0 (by simp) (by omega)
    have wp1_8 := wp1 8 (by simp) (by omega)
    have wp1_16 := wp1 16 (by simp) (by omega)
    have wp1_24 := wp1 24 (by simp) (by omega)
    have wp1_32 := wp1 32 (by simp) (by omega)
    have wp1_40 := wp1 40 (by simp) (by omega)
    have wp2 := word_after_write (view := ⟨r, 56⟩) written_2
    have wp2_0 := wp2 0 (by simp) (by omega)
    have wp2_8 := wp2 8 (by simp) (by omega)
    have wp2_16 := wp2 16 (by simp) (by omega)
    have wp2_24 := wp2 24 (by simp) (by omega)
    have wp2_32 := wp2 32 (by simp) (by omega)
    have wp2_40 := wp2 40 (by simp) (by omega)
    have wp3 := word_after_write (view := ⟨r, 56⟩) written_3
    have wp3_0 := wp3 0 (by simp) (by omega)
    have wp3_8 := wp3 8 (by simp) (by omega)
    have wp3_16 := wp3 16 (by simp) (by omega)
    have wp3_24 := wp3 24 (by simp) (by omega)
    have wp3_32 := wp3 32 (by simp) (by omega)
    have wp3_40 := wp3 40 (by simp) (by omega)
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp (disch := assumption) only [wb] at *
    simp only [Gas.of, Gas.refundStateGas, Gas.mk.injEq]
    simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, wp2_0, wp2_8, wp2_16, wp2_24, wp2_32, wp2_40, wp3_0, wp3_8, wp3_16, wp3_24, wp3_32, wp3_40, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true, BitVec.toInt_zero]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl
  · simp only [Bool.not_eq_true] at ‹¬track = true›
    subst ‹track = false›
    have wp0 := word_after_write (view := ⟨r, 56⟩) written
    have wp0_0 := wp0 0 (by simp) (by omega)
    have wp0_8 := wp0 8 (by simp) (by omega)
    have wp0_16 := wp0 16 (by simp) (by omega)
    have wp0_24 := wp0 24 (by simp) (by omega)
    have wp0_32 := wp0 32 (by simp) (by omega)
    have wp0_40 := wp0 40 (by simp) (by omega)
    have wp1 := word_after_write (view := ⟨r, 56⟩) written_1
    have wp1_0 := wp1 0 (by simp) (by omega)
    have wp1_8 := wp1 8 (by simp) (by omega)
    have wp1_16 := wp1 16 (by simp) (by omega)
    have wp1_24 := wp1 24 (by simp) (by omega)
    have wp1_32 := wp1 32 (by simp) (by omega)
    have wp1_40 := wp1 40 (by simp) (by omega)
    have wp2 := word_after_write (view := ⟨r, 56⟩) written_2
    have wp2_0 := wp2 0 (by simp) (by omega)
    have wp2_8 := wp2 8 (by simp) (by omega)
    have wp2_16 := wp2 16 (by simp) (by omega)
    have wp2_24 := wp2 24 (by simp) (by omega)
    have wp2_32 := wp2 32 (by simp) (by omega)
    have wp2_40 := wp2 40 (by simp) (by omega)
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp (disch := assumption) only [wb] at *
    simp only [Gas.of, Gas.refundStateGas, Gas.mk.injEq]
    simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, wp2_0, wp2_8, wp2_16, wp2_24, wp2_32, wp2_40, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true, BitVec.toInt_zero]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `RefundStateGas` returns state gas to the reservoir as `Gas.refundStateGas` does. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.RefundStateGas
