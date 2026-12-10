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

/-- Two `EthereumGasPolicy` references that share no byte. -/
def Disjoint56 (p c : Reference) : Prop :=
  p.allocation ≠ c.allocation ∨ p.offset + 56 ≤ c.offset ∨ c.offset + 56 ≤ p.offset

bind_entry entry (initial : Memory) (p c : Reference) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address p), .reference (.address c)] from initial allocating formed

def contract : MethodContract (Reference × Reference) Unit where
  args x := [.reference (.address x.1), .reference (.address x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, 56⟩, ⟨x.2, 56⟩] [⟨x.1, 56⟩] ∧ Disjoint56 x.1 x.2
  footprint x := [(x.1, 56)]
  post x initial final _ :=
    Gas.of ⟨x.1, 56⟩ final = Gas.refund (Gas.of ⟨x.1, 56⟩ initial) (Gas.of ⟨x.2, 56⟩ initial)

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨p, c⟩ memory ⟨valid, apart⟩
  obtain ⟨entered, enter⟩ := entry.checked memory p c valid.wellFormed
  have frame := enter.frame [(p, 56)]
  have apartAt : ∀ k, k + 8 ≤ 56 → c.allocation ≠ p.allocation ∨ c.offset + 56 ≤ p.offset + k ∨
      p.offset + k + 8 ≤ c.offset := by
    intro k hk; dsimp only [Disjoint56] at apart; rcases apart with h | h | h
    · exact Or.inl (Ne.symm h)
    · exact Or.inr (Or.inr (by omega))
    · exact Or.inr (Or.inl (by omega))
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨?_, (), rfl, ?_⟩
  · exact ((((Confined.write_offset written (by simp [numberBytes])).trans
      (Confined.write_offset written_1 (by simp [numberBytes]))).trans
      (Confined.write_offset written_2 (by simp [numberBytes]))).trans
      (Confined.write_offset written_3 (by simp [numberBytes]))).trans
      (Confined.write_offset written_4 (by simp [numberBytes]))
  dsimp only [contract]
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
  have wp2 := word_after_write (view := ⟨p, 56⟩) written_2
  have wp2_0 := wp2 0 (by simp) (by omega)
  have wp2_8 := wp2 8 (by simp) (by omega)
  have wp2_16 := wp2 16 (by simp) (by omega)
  have wp2_24 := wp2 24 (by simp) (by omega)
  have wp2_32 := wp2 32 (by simp) (by omega)
  have wp2_40 := wp2 40 (by simp) (by omega)
  have wc2_0 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 0 (by simp)
  have wc2_8 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 8 (by simp)
  have wc2_16 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 16 (by simp)
  have wc2_24 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 24 (by simp)
  have wc2_32 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 32 (by simp)
  have wc2_40 := word_after_write_apart (view := ⟨c, 56⟩) written_2 (apartAt _ (by omega)) 40 (by simp)
  have wp3 := word_after_write (view := ⟨p, 56⟩) written_3
  have wp3_0 := wp3 0 (by simp) (by omega)
  have wp3_8 := wp3 8 (by simp) (by omega)
  have wp3_16 := wp3 16 (by simp) (by omega)
  have wp3_24 := wp3 24 (by simp) (by omega)
  have wp3_32 := wp3 32 (by simp) (by omega)
  have wp3_40 := wp3 40 (by simp) (by omega)
  have wc3_0 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 0 (by simp)
  have wc3_8 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 8 (by simp)
  have wc3_16 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 16 (by simp)
  have wc3_24 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 24 (by simp)
  have wc3_32 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 32 (by simp)
  have wc3_40 := word_after_write_apart (view := ⟨c, 56⟩) written_3 (apartAt _ (by omega)) 40 (by simp)
  have wp4 := word_after_write (view := ⟨p, 56⟩) written_4
  have wp4_0 := wp4 0 (by simp) (by omega)
  have wp4_8 := wp4 8 (by simp) (by omega)
  have wp4_16 := wp4 16 (by simp) (by omega)
  have wp4_24 := wp4 24 (by simp) (by omega)
  have wp4_32 := wp4 32 (by simp) (by omega)
  have wp4_40 := wp4 40 (by simp) (by omega)
  have wc4_0 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 0 (by simp)
  have wc4_8 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 8 (by simp)
  have wc4_16 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 16 (by simp)
  have wc4_24 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 24 (by simp)
  have wc4_32 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 32 (by simp)
  have wc4_40 := word_after_write_apart (view := ⟨c, 56⟩) written_4 (apartAt _ (by omega)) 40 (by simp)
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.refund, Gas.mk.injEq]
  simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wc0_0, wc0_8, wc0_16, wc0_24, wc0_32, wc0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, wc1_0, wc1_8, wc1_16, wc1_24, wc1_32, wc1_40, wp2_0, wp2_8, wp2_16, wp2_24, wp2_32, wp2_40, wc2_0, wc2_8, wc2_16, wc2_24, wc2_32, wc2_40, wp3_0, wp3_8, wp3_16, wp3_24, wp3_32, wp3_40, wc3_0, wc3_8, wc3_16, wc3_24, wc3_32, wc3_40, wp4_0, wp4_8, wp4_16, wp4_24, wp4_32, wp4_40, wc4_0, wc4_8, wc4_16, wc4_24, wc4_32, wc4_40, ite_true, ite_false, Nat.reduceEqDiff]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `Refund` adds a disjoint child policy's five counters into the parent's (`Gas.refund`). -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.Refund
