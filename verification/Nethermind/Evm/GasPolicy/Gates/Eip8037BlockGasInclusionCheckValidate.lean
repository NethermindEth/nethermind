import Extracted
import CIL.Verification
import CIL.Safety.MethodContract
import CIL.Safety.SymbolicExecution
import CIL.Safety.LoopScaffold
import CIL.Safety.LocalSnapshotSteps
import Nethermind.Evm.GasPolicy.Model
open CIL.Safety
open GasPolicyProof
set_option maxRecDepth 100000

namespace GasPolicyProof.Eip8037BlockGasInclusionCheckValidate

def contract : MethodContract (BitVec 64 × BitVec 64 × BitVec 64 × BitVec 64 × BitVec 64) (BitVec 32) where
  args x := [.scalar (.i64 x.1), .scalar (.i64 x.2.1), .scalar (.i64 x.2.2.1),
    .scalar (.i64 x.2.2.2.1), .scalar (.i64 x.2.2.2.2)]
  results r := [.scalar (.i32 r)]
  pre _ memory := memory.WellFormed
  footprint _ := []
  post x _ _ r := r = inclusionOutcome x.1 x.2.1 x.2.2.1 x.2.2.2.1 x.2.2.2.2

bind_entry entry (initial : Memory) (l e s er sr : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.scalar (.i64 l), .scalar (.i64 e), .scalar (.i64 s), .scalar (.i64 er),
    .scalar (.i64 sr)] from initial allocating formed

/-- `Validate` returns `inclusionOutcome`: 0 exactly when both of EthLib's block inclusion checks pass (`inclusionOutcome_ok_iff`), else the failing dimension. -/
theorem correctness : contract.Holds Extracted.program 0 := by
  rintro ⟨l, e, s, er, sr⟩ memory formed
  obtain ⟨h0, h1, entered, enter⟩ := entry.checked memory l e s er sr formed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 4 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  all_goals refine ⟨frameConfined, _, rfl, ?_⟩
  all_goals (show _ = inclusionOutcome _ _ _ _ _; unfold inclusionOutcome)
  all_goals simp only [BitVec.not_le, BitVec.lt_def, BitVec.le_def] at *
  all_goals split <;> (try split) <;> (try split) <;> (try split) <;> first | rfl | omega
#print axioms correctness

end GasPolicyProof.Eip8037BlockGasInclusionCheckValidate
