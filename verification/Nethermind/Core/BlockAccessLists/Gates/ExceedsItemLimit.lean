import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Core.BlockAccessLists.ItemLimit
open CIL.Safety
open BalProof
set_option maxRecDepth 100000

namespace BalProof.ExceedsItemLimit

def contract : MethodContract (BitVec 64 × BitVec 64) (BitVec 32) where
  args x := [.scalar (.i64 x.1), .scalar (.i64 x.2)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = exceedsItemLimit x.1 x.2

bind_entry entry (initial : Memory) (c g : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 c), .scalar (.i64 g)] from initial allocating formed

/-- `ExceedsItemLimit` returns `exceedsItemLimit`: by `check_eq_ok_iff_exceedsItemLimit`, it returns
0 on the item count of a list exactly when that list is within EthLib's size rule. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨itemCount, gasLimit⟩ memory formed
  obtain ⟨entered, enter⟩ := entry.checked memory itemCount gasLimit formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  -- The method has no home, so its frame leaves the caller's memory as it found it.
  all_goals first
    | refine ⟨frameConfined, _, rfl, ?_⟩
    | refine ⟨Confined.frame_round_trip enter.setup (MemoryBelow.refl _ _) (Nat.le_refl _), _, rfl,
        ?_⟩
    | refine ⟨?_, _, rfl, ?_⟩
  all_goals try (show _ = exceedsItemLimit _ _; unfold exceedsItemLimit)
  all_goals try simp only [BitVec.slt_iff_toInt_lt, BitVec.sle_iff_toInt_le, BitVec.lt_def,
    BitVec.le_def, BitVec.not_le, BitVec.not_lt, BitVec.toNat_udiv, BitVec.toNat_ofNat,
    BitVec.toInt_zero, Nat.reducePow, Nat.reduceMod] at *
  all_goals split <;> (try split) <;> first | rfl | omega
#print axioms correctness

end BalProof.ExceedsItemLimit
