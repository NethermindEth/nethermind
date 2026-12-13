import Extracted
import CIL.Verification
import CIL.Safety.SymbolicExecution
import CIL.Safety.MethodContract
import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Evm.Precompiles.ModExp.Model
open CIL.Safety
open ModExpProof

namespace ModExpProof.MultComplexity

bind_entry entry (initial : Memory) (a b flag : BitVec 32) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i32 a), .scalar (.i32 b), .scalar (.i32 flag)]
    from initial allocating formed

def contract : MethodContract (BitVec 32 × BitVec 32 × Bool) (BitVec 64) where
  args x := [.scalar (.i32 x.1), .scalar (.i32 x.2.1), .scalar (.i32 (if x.2.2 then 1 else 0))]
  results r := [.scalar (.i64 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = multComplexity x.1 x.2.1 x.2.2

/-- `MultComplexity` returns `multComplexity`, which `complexity_eq` relates to EthLib's
    `complexity` from Berlin. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨a, b, flag⟩ memory formed
  dsimp only [contract] at formed ⊢
  cases flag <;> simp only [Bool.false_eq_true, ↓reduceIte]
  · obtain ⟨_, _, _, enter⟩ := entry.checked memory a b 0 formed
    have frame := enter.frame []
    by_cases branch : b < a <;> cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch]
    all_goals exact ⟨frameConfined, _, rfl, by simp [multComplexity, branch]⟩
  · obtain ⟨_, _, _, enter⟩ := entry.checked memory a b 1 formed
    have frame := enter.frame []
    by_cases branch : b < a
    · by_cases large : 32#32 < a <;>
        cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch, large]
      all_goals exact ⟨frameConfined, _, rfl, by simp [multComplexity, branch, large]⟩
    · by_cases large : 32#32 < b <;>
        cil_contract_steps (snapshots := frame.snapshots) [enter.setup, branch, large]
      all_goals exact ⟨frameConfined, _, rfl, by simp [multComplexity, branch, large]⟩
#print axioms correctness

end ModExpProof.MultComplexity
