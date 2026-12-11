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

namespace GasPolicyProof.RestoreChildStateGasOnHalt

bind_entry entry (initial : Memory) (p c : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address p), .reference (.address c)] from initial allocating formed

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

def contract : MethodContract (Reference × Reference) Unit where
  args x := [.reference (.address x.1), .reference (.address x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, policyBytes⟩, ⟨x.2, policyBytes⟩] [⟨x.1, policyBytes⟩] ∧ Disjoint56 x.1 x.2
  footprint x := [(x.1, policyBytes)]
  post x initial final _ :=
    Gas.of ⟨x.1, policyBytes⟩ final = Gas.restoreChildOnHalt (Gas.of ⟨x.1, policyBytes⟩ initial) (Gas.of ⟨x.2, policyBytes⟩ initial)

/-- The precondition is satisfiable, with disjoint policies. -/
example : contract.pre (fixtureRef 0, fixtureRef 1) policies := disjoint_satisfiable

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨p, c⟩ memory ⟨valid, apart⟩
  obtain ⟨home, entered, enter⟩ := entry.checked memory p c valid.wellFormed
  have frame := enter.frame [(p, policyBytes)]
  have apartAt := apart.apartAt
  have oldP : p.allocation < memory.nextIdentity := valid.input_bound (input := ⟨p, policyBytes⟩) (by simp)
  have oldC : c.allocation < memory.nextIdentity := valid.input_bound (input := ⟨c, policyBytes⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  refine ⟨frameConfined, (), rfl, ?_⟩
  dsimp only [contract]
  rw [Gas.of_below frameLeaveBelow ⟨p, policyBytes⟩ oldP]
  rw [Gas.of_below lastCallBelow ⟨c, policyBytes⟩ oldC] at *
  have wlP := (⟨p, policyBytes⟩ : ArgumentView).word_below ‹MemoryBelow memory.nextIdentity memory storedLocal› oldP
  have wlC := (⟨c, policyBytes⟩ : ArgumentView).word_below ‹MemoryBelow memory.nextIdentity memory storedLocal› oldC
  have wp0 := Gas.words_after_write (view := ⟨p, policyBytes⟩) written
  have wc0 := Gas.words_after_write_apart (view := ⟨c, policyBytes⟩) written (apartAt _ (by omega))
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.restoreChildOnHalt, Gas.mk.injEq]
  simp only [wp0, wc0, wlP, wlC, ite_true, ite_false, Nat.reduceEqDiff]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `RestoreChildStateGasOnHalt` merges a halted child into the parent as `Gas.restoreChildOnHalt` does. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.RestoreChildStateGasOnHalt
