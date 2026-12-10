import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import Nethermind.Evm.GasPolicy.Model
open CIL.Safety
open GasPolicyProof

namespace GasPolicyProof.CombineBlockGas

def contract : MethodContract (BitVec 64 × BitVec 64) (BitVec 64) where
  args x := [.scalar (.i64 x.1), .scalar (.i64 x.2)]
  results r := [.scalar (.i64 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = combineBlockGas x.1 x.2

/-- `CombineBlockGas` returns the block gas used: the larger of the execution and state counts (`combineBlockGas`, equal to EthLib's `BlockGas.gasUsed` by `combineBlockGas_eq`). -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨a, b⟩ initial formed
  obtain ⟨fuel, ran⟩ : ∃ fuel, invoke Extracted.program fuel 0 [.scalar (.i64 a), .scalar (.i64 b)]
      initial = .ok (initial, [.scalar (.i64 (combineBlockGas a b))]) := by
    cil_checked_steps
    unfold combineBlockGas
    congr 4
    rw [show max (a.toNat : Int) b.toNat = ((max a.toNat b.toNat : Nat) : Int) by omega,
      BitVec.ofInt_natCast]
  exact ⟨fuel, _, ran, Confined.refl _ _, _, rfl, rfl⟩
#print axioms correctness

end GasPolicyProof.CombineBlockGas
