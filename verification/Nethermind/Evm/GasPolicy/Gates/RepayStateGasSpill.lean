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

def contract : MethodContract Reference Unit where
  args r := [.reference (.address r)]
  results _ := []
  pre r memory := ValidCall memory [⟨r, 56⟩] [⟨r, 56⟩]
  footprint r := [(r, 56)]
  post r initial final _ := Gas.of ⟨r, 56⟩ final = (Gas.of ⟨r, 56⟩ initial).repay

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro r memory valid
  dsimp only [contract] at valid
  obtain ⟨home, entered, enter⟩ := entry.checked memory r valid.wellFormed
  have frame := enter.frame [(r, 56)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 56⟩) (by simp)
  have atEntry : Gas.of ⟨r, 56⟩ entered = Gas.of ⟨r, 56⟩ memory := by
    simp only [Gas.of, valid.input_word_after_enterFrame enter.setup ⟨r, 56⟩ (by simp)]
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  split
  · cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    refine ⟨frameConfined, (), rfl, ?_⟩
    dsimp only [contract]
    rw [Gas.of_below frameLeaveBelow _ old]
    rw [atEntry] at *
    have w2 := word_after_write (view := ⟨r, 56⟩) written_2
    have w1 := word_after_write (view := ⟨r, 56⟩) written_1
    have w0 := word_after_write (view := ⟨r, 56⟩) written
    have wl := (⟨r, 56⟩ : ArgumentView).word_below walkBelow old
    simp only [word_zero, word_drop] at w0 w1 w2
    unfold Gas.repay
    dsimp only
    rw [ite_eq_right (by unfold smin; exact Int.not_le.mpr ‹_›)]
    simp only [Gas.of, Gas.mk.injEq]
    have w2_0 := w2 0 (by decide) (by decide)
    have w2_8 := w2 8 (by decide) (by decide)
    have w2_16 := w2 16 (by decide) (by decide)
    have w2_24 := w2 24 (by decide) (by decide)
    have w2_32 := w2 32 (by decide) (by decide)
    have w2_40 := w2 40 (by decide) (by decide)
    have w1_0 := w1 0 (by decide) (by decide)
    have w1_8 := w1 8 (by decide) (by decide)
    have w1_16 := w1 16 (by decide) (by decide)
    have w1_24 := w1 24 (by decide) (by decide)
    have w1_32 := w1 32 (by decide) (by decide)
    have w1_40 := w1 40 (by decide) (by decide)
    have w0_0 := w0 0 (by decide) (by decide)
    have w0_8 := w0 8 (by decide) (by decide)
    have w0_16 := w0 16 (by decide) (by decide)
    have w0_24 := w0 24 (by decide) (by decide)
    have w0_32 := w0 32 (by decide) (by decide)
    have w0_40 := w0 40 (by decide) (by decide)
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩
    all_goals simp only [w2_0, w2_8, w2_16, w2_24, w2_32, w2_40, w1_0, w1_8, w1_16, w1_24, w1_32,
      w1_40, w0_0, w0_8, w0_16, w0_24, w0_32, w0_40, wl, smin, ite_true, ite_false,
      Nat.reduceEqDiff]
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
