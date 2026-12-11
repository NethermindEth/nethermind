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

namespace GasPolicyProof.RepayStateGasSpill

bind_entry entry (initial : Memory) (r : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r)] from initial allocating formed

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

def contract : MethodContract Reference Unit where
  args r := [.reference (.address r)]
  results _ := []
  pre r memory := ValidCall memory [⟨r, policyBytes⟩] [⟨r, policyBytes⟩]
  footprint r := [(r, policyBytes)]
  post r initial final _ := Gas.of ⟨r, policyBytes⟩ final = (Gas.of ⟨r, policyBytes⟩ initial).repay

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro r memory valid
  dsimp only [contract] at valid
  obtain ⟨home, entered, enter⟩ := entry.checked memory r valid.wellFormed
  have frame := enter.frame [(r, policyBytes)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, policyBytes⟩) (by simp)
  have atEntry : Gas.of ⟨r, policyBytes⟩ entered = Gas.of ⟨r, policyBytes⟩ memory := by
    simp only [Gas.of, valid.input_word_after_enterFrame enter.setup ⟨r, policyBytes⟩ (by simp)]
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  split
  · cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    refine ⟨frameConfined, (), rfl, ?_⟩
    dsimp only [contract]
    rw [Gas.of_below frameLeaveBelow _ old]
    rw [atEntry] at *
    have w2 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_2
    have w1 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written_1
    have w0 := Gas.words_after_write (view := ⟨r, policyBytes⟩) written
    have wl := (⟨r, policyBytes⟩ : ArgumentView).word_below walkBelow old
    simp only [word_zero, word_drop] at w0 w1 w2
    unfold Gas.repay
    dsimp only
    rw [ite_eq_right (by unfold smin; exact Int.not_le.mpr ‹_›)]
    simp only [Gas.of, Gas.mk.injEq]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩
    all_goals simp only [w2, w1, w0, wl, smin, ite_true, ite_false, Nat.reduceEqDiff]
    all_goals rfl
  · cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    refine ⟨frameConfined, (), rfl, ?_⟩
    dsimp only [contract]
    rw [Gas.of_below frameLeaveBelow _ old, Gas.of_below walkBelow _ old]
    rw [atEntry] at *
    unfold Gas.repay
    dsimp only
    rw [ite_eq_left (by unfold smin; exact Int.not_lt.mp ‹_›)]

/-- `RepayStateGasSpill` leaves the policy as the model's `Gas.repay`: the reservoir repays the unrefunded spill to the execution gas. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.RepayStateGasSpill
