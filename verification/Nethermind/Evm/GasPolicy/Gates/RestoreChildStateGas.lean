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

namespace GasPolicyProof.RestoreChildStateGas

def Disjoint56 (p c : Reference) : Prop :=
  p.allocation ≠ c.allocation ∨ p.offset + 56 ≤ c.offset ∨ c.offset + 56 ≤ p.offset

bind_entry entry (initial : Memory) (p c : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address p), .reference (.address c)] from initial allocating formed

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

def contract : MethodContract (Reference × Reference) Unit where
  args x := [.reference (.address x.1), .reference (.address x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, 56⟩, ⟨x.2, 56⟩] [⟨x.1, 56⟩] ∧ Disjoint56 x.1 x.2
  footprint x := [(x.1, 56)]
  post x initial final _ :=
    Gas.of ⟨x.1, 56⟩ final = Gas.restoreChild (Gas.of ⟨x.1, 56⟩ initial) (Gas.of ⟨x.2, 56⟩ initial)

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨p, c⟩ memory ⟨valid, apart⟩
  obtain ⟨home, entered, enter⟩ := entry.checked memory p c valid.wellFormed
  have frame := enter.frame [(p, 56)]
  have apartAt : ∀ k, k + 8 ≤ 56 → c.allocation ≠ p.allocation ∨ c.offset + 56 ≤ p.offset + k ∨
      p.offset + k + 8 ≤ c.offset := by
    intro k hk; dsimp only [Disjoint56] at apart; rcases apart with h | h | h
    · exact Or.inl (Ne.symm h)
    · exact Or.inr (Or.inr (by omega))
    · exact Or.inr (Or.inl (by omega))
  have oldP : p.allocation < memory.nextIdentity := valid.input_bound (input := ⟨p, 56⟩) (by simp)
  have oldC : c.allocation < memory.nextIdentity := valid.input_bound (input := ⟨c, 56⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup, spill_holds, spillContract]
  refine ⟨frameConfined, (), rfl, ?_⟩
  dsimp only [contract]
  rw [Gas.of_below frameLeaveBelow ⟨p, 56⟩ oldP]
  rw [Gas.of_below lastCallBelow ⟨c, 56⟩ oldC] at *
  have wlP := (⟨p, 56⟩ : ArgumentView).word_below ‹MemoryBelow memory.nextIdentity memory storedLocal› oldP
  have wlC := (⟨c, 56⟩ : ArgumentView).word_below ‹MemoryBelow memory.nextIdentity memory storedLocal› oldC
  have wp0 := word_after_write (view := ⟨p, 56⟩) written
  have wp0_0 := wp0 0 (by simp) (by omega)
  have wp0_8 := wp0 8 (by simp) (by omega)
  have wp0_16 := wp0 16 (by simp) (by omega)
  have wp0_24 := wp0 24 (by simp) (by omega)
  have wp0_32 := wp0 32 (by simp) (by omega)
  have wp0_40 := wp0 40 (by simp) (by omega)
  have wc0_0 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 0 (by simp)
  have wc0_8 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 8 (by simp)
  have wc0_16 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 16 (by simp)
  have wc0_24 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 24 (by simp)
  have wc0_32 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 32 (by simp)
  have wc0_40 := word_after_write_apart (view := ⟨c, 56⟩) written (apartAt _ (by omega)) 40 (by simp)
  have wp1 := word_after_write (view := ⟨p, 56⟩) written_1
  have wp1_0 := wp1 0 (by simp) (by omega)
  have wp1_8 := wp1 8 (by simp) (by omega)
  have wp1_16 := wp1 16 (by simp) (by omega)
  have wp1_24 := wp1 24 (by simp) (by omega)
  have wp1_32 := wp1 32 (by simp) (by omega)
  have wp1_40 := wp1 40 (by simp) (by omega)
  have wc1_0 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 0 (by simp)
  have wc1_8 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 8 (by simp)
  have wc1_16 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 16 (by simp)
  have wc1_24 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 24 (by simp)
  have wc1_32 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 32 (by simp)
  have wc1_40 := word_after_write_apart (view := ⟨c, 56⟩) written_1 (apartAt _ (by omega)) 40 (by simp)
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.restoreChild, Gas.mk.injEq]
  simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wc0_0, wc0_8, wc0_16, wc0_24, wc0_32, wc0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, wc1_0, wc1_8, wc1_16, wc1_24, wc1_32, wc1_40, wlP, wlC, ite_true, ite_false, Nat.reduceEqDiff]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `RestoreChildStateGas` merges a reverted child into the parent as `Gas.restoreChild` does. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.RestoreChildStateGas
