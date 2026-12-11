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

namespace GasPolicyProof.Refund

bind_entry entry (initial : Memory) (p c : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address p), .reference (.address c)] from initial allocating formed

def contract : MethodContract (Reference × Reference) Unit where
  args x := [.reference (.address x.1), .reference (.address x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩, ⟨x.2, policyBytes⟩] [⟨x.1, policyBytes⟩] ∧ Disjoint56 x.1 x.2
  footprint x := [(x.1, policyBytes)]
  post x initial final _ :=
    Gas.of ⟨x.1, policyBytes⟩ final = Gas.refund (Gas.of ⟨x.1, policyBytes⟩ initial) (Gas.of ⟨x.2, policyBytes⟩ initial)

/-- The precondition is satisfiable, with disjoint policies. -/
example : contract.pre (fixtureRef 0, fixtureRef 1) policies := disjoint_satisfiable

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨p, c⟩ memory ⟨valid, apart⟩
  obtain ⟨entered, enter⟩ := entry.checked memory p c valid.wellFormed
  have frame := enter.frame [(p, policyBytes)]
  have apartAt := apart.apartAt
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨?_, (), rfl, ?_⟩
  · exact ((((Confined.write_offset written (by simp [numberBytes])).trans
      (Confined.write_offset written_1 (by simp [numberBytes]))).trans
      (Confined.write_offset written_2 (by simp [numberBytes]))).trans
      (Confined.write_offset written_3 (by simp [numberBytes]))).trans
      (Confined.write_offset written_4 (by simp [numberBytes]))
  dsimp only [contract]
  have wp0 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written
  have wc0 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written (apartAt _ (by omega))
  have wp1 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written_1
  have wc1 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written_1 (apartAt _ (by omega))
  have wp2 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written_2
  have wc2 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written_2 (apartAt _ (by omega))
  have wp3 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written_3
  have wc3 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written_3 (apartAt _ (by omega))
  have wp4 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written_4
  have wc4 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written_4 (apartAt _ (by omega))
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.refund, Gas.mk.injEq]
  simp only [wp0, wc0, wp1, wc1, wp2, wc2, wp3, wc3, wp4, wc4, ite_true, ite_false, Nat.reduceEqDiff]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `Refund` adds a disjoint child policy's five counters into the parent's (`Gas.refund`). -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.Refund
