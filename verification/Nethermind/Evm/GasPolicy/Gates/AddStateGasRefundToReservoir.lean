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

namespace GasPolicyProof.AddStateGasRefundToReservoir

bind_entry entry (initial : Memory) (r : Reference) (amount : BitVec 64) (track : Bool)
    (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i64 amount),
    .scalar (.i32 (if track then 1 else 0))] from initial allocating formed

bind_entry trackEntry (initial : Memory) (r : Reference) (amount : BitVec 64)
    (formed : initial.WellFormed) :=
  Extracted.method1 with [.reference (.address r), .scalar (.i64 amount)] from initial allocating formed

bind_entry spillEntry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method2 with [.reference (.address r)] from initial allocating formed

def spillContract : MethodContract Reference (BitVec 64) where
  args r := [.reference (.address r)]
  results v := [.scalar (.i64 v)]
  pre r memory := ValidCall memory [⟨r, policyBytes⟩] []
  footprint _ := []
  post r initial _ v := v = (Gas.of ⟨r, policyBytes⟩ initial).netSpill

theorem spill_holds : spillContract.Holds Extracted.program 2 := by
  rintro r memory valid
  dsimp only [spillContract] at valid
  obtain ⟨entered, enter⟩ := spillEntry.checked memory r valid.wellFormed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨Confined.refl _ _, _, rfl, ?_⟩
  rfl

/-- `TrackStateGasSpillRefund`: marks up to `amount` of the net spill as refunded, and returns it. -/
def trackContract : MethodContract (Reference × BitVec 64) (BitVec 64) where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results v := [.scalar (.i64 v)]
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final v :=
    ValidCall final [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩] ∧ v = smin x.2 (Gas.of ⟨x.1, policyBytes⟩ initial).netSpill ∧
      Gas.of ⟨x.1, policyBytes⟩ final = { Gas.of ⟨x.1, policyBytes⟩ initial with
        spillRefunded := (Gas.of ⟨x.1, policyBytes⟩ initial).spillRefunded + v }

set_option maxHeartbeats 0 in
theorem track_holds : trackContract.Holds Extracted.program 1 := by
  rintro ⟨r, amount⟩ memory valid
  dsimp only [trackContract] at valid
  obtain ⟨h0, entered, enter⟩ := trackEntry.checked memory r amount valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  refine ⟨frameConfined, _, rfl, ?_, ?_⟩
  · exact valid.after_below (((‹MemoryBelow memory.nextIdentity memory storedLocal›.accessBelow).trans
      (write_preserves_access_below written memory.nextIdentity)).trans frameLeaveBelow.accessBelow)
      (Nat.le_refl _) (leaveFrame_preserves_wellFormed _ _ ‹stored.WellFormed›)
  rw [Gas.of_below lastCallBelow _ old] at *
  refine ⟨rfl, ?_⟩
  rw [Gas.of_below frameLeaveBelow _ old]
  have wb := fun {X : Memory} (h : MemoryBelow memory.nextIdentity memory X) o =>
    (⟨r, policyBytes⟩ : ArgumentView).word_below h old o
  have wp0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.mk.injEq]
  simp only [wp0, ite_true, ite_false, Nat.reduceEqDiff]
  try simp (disch := assumption) only [wb]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

def contract : MethodContract (Reference × BitVec 64 × Bool) Unit where
  args x := [.reference (.address x.1), .scalar (.i64 x.2.1), .scalar (.i32 (if x.2.2 then 1 else 0))]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩] [⟨x.1, policyBytes⟩]
  footprint x := [(x.1, policyBytes)]
  post x initial final _ :=
    Gas.of ⟨x.1, policyBytes⟩ final = (Gas.of ⟨x.1, policyBytes⟩ initial).addRefundToReservoir x.2.1 x.2.2

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨r, amount, track⟩ memory valid
  dsimp only [contract] at valid
  obtain ⟨h0, entered, enter⟩ := entry.checked memory r amount track valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, track_holds, trackContract]
  iterate 4 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [track_holds, trackContract]
    | cil_contract_steps (snapshots := frame.snapshots) [track_holds, trackContract])))
  all_goals try
    obtain ⟨-, callFramed, callValid, callOut, callGas⟩ := call
    have callStored := callValid.after_write lastLocalWrite
    cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
  all_goals refine ⟨frameConfined, (), rfl, ?_⟩
  all_goals dsimp only [contract]
  all_goals rw [Gas.of_below frameLeaveBelow _ old]
  all_goals have wb := fun {X Y : Memory} (h : MemoryBelow memory.nextIdentity X Y) o =>
    (⟨r, policyBytes⟩ : ArgumentView).word_below h old o
  · subst ‹track = true›
    dsimp only at callGas callOut
    simp only [Gas.of, Gas.mk.injEq] at callGas
    obtain ⟨c0, c8, c16, c24, c32, c40⟩ := callGas
    subst callOut
    have wp0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
    have wp1 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_1
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    try simp (disch := assumption) only [wb] at *
    simp only [Gas.addRefundToReservoir, Gas.mk.injEq]
    simp only [wp0, wp1, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true,
      BitVec.toInt_zero, c0, c8, c16, c24, c32, c40]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl
  · simp only [Bool.not_eq_true] at ‹¬track = true›
    subst ‹track = false›
    have wp0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
    have wp1 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_1
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    try simp (disch := assumption) only [wb] at *
    simp only [Gas.addRefundToReservoir, Gas.mk.injEq]
    simp only [wp0, wp1, ite_true, ite_false, Nat.reduceEqDiff]
    try simp (disch := assumption) only [wb]
    try simp only [Gas.netSpill, smin, smax, ite_true, ite_false, Bool.false_eq_true,
      BitVec.toInt_zero]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `AddStateGasRefundToReservoir` credits the reservoir as `Gas.addRefundToReservoir` does. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.AddStateGasRefundToReservoir
