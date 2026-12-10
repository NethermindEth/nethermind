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

namespace GasPolicyProof.TryConsumeStateGas

bind_entry entry (initial : Memory) (r : Reference) (cost : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method0 with [.reference (.address r), .scalar (.i64 cost)] from initial allocating formed

bind_entry spillEntry (initial : Memory) (r : Reference) (cost : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method3 with [.reference (.address r), .scalar (.i64 cost)] from initial allocating formed

def spillContract : MethodContract (Reference × BitVec 64) (BitVec 64) where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results v := [.scalar (.i64 v)]
  pre x memory := ValidCall memory [⟨x.1, 56⟩] []
  footprint _ := []
  post x initial _ v := v = (Gas.of ⟨x.1, 56⟩ initial).stateGasSpill x.2

set_option maxHeartbeats 0 in
theorem spill_holds : spillContract.Holds Extracted.program 3 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [spillContract] at valid
  obtain ⟨h0, entered, enter⟩ := spillEntry.checked memory r cost valid.wellFormed
  have frame := enter.frame []
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 4 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) []
    | cil_contract_steps (snapshots := frame.snapshots) [])))
  all_goals refine ⟨frameConfined, _, rfl, ?_⟩
  all_goals simp only [spillContract, Gas.stateGasSpill, Gas.of]
  all_goals first | trivial | (simp (disch := omega) only [if_pos, if_neg])
  all_goals (try trivial)
  all_goals (by_cases c2 : BitVec.toInt (({ reference := r, width := 56 } : ArgumentView).word memory 8) ≤ 0 <;>
    by_cases c3 : BitVec.toInt (({ reference := r, width := 56 } : ArgumentView).word memory 8) < cost.toInt <;>
    simp only [c2, c3, ite_true, ite_false] <;> first | rfl | omega)

bind_entry rawEntry (initial : Memory) (r : Reference) (cost : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method2 with [.reference (.address r), .scalar (.i64 cost)] from initial allocating formed

bind_entry tryEntry (initial : Memory) (r : Reference) (cost : BitVec 64) (formed : initial.WellFormed) :=
  Extracted.method1 with [.reference (.address r), .scalar (.i64 cost)] from initial allocating formed

/-- `ConsumeRaw`: subtracts `cost` from `Value`. -/
def rawContract : MethodContract (Reference × BitVec 64) Unit where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results _ := []
  pre x memory := ValidCall memory [⟨x.1, 56⟩] [⟨x.1, 56⟩]
  footprint x := [(x.1, 56)]
  post x initial final _ := ValidCall final [⟨x.1, 56⟩] [⟨x.1, 56⟩] ∧
    Gas.of ⟨x.1, 56⟩ final = { Gas.of ⟨x.1, 56⟩ initial with
      value := (Gas.of ⟨x.1, 56⟩ initial).value - x.2 }

set_option maxHeartbeats 0 in
theorem raw_holds : rawContract.Holds Extracted.program 2 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [rawContract] at valid
  obtain ⟨entered, enter⟩ := rawEntry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, 56)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 56⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  refine ⟨Confined.write_offset written (by simp [numberBytes]), (), rfl, storedCall, ?_⟩
  have wp0 := word_after_write (view := ⟨r, 56⟩) written
  have wp0_0 := wp0 0 (by simp) (by omega)
  have wp0_8 := wp0 8 (by simp) (by omega)
  have wp0_16 := wp0 16 (by simp) (by omega)
  have wp0_24 := wp0 24 (by simp) (by omega)
  have wp0_32 := wp0 32 (by simp) (by omega)
  have wp0_40 := wp0 40 (by simp) (by omega)
  simp only [word_zero, word_drop, offset4, offset5, offset6] at *
  simp only [Gas.of, Gas.mk.injEq]
  simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, ite_true, ite_false, Nat.reduceEqDiff]
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `TryConsume`: subtracts `cost` from `Value` when it is enough, and says whether it was. -/
def tryContract : MethodContract (Reference × BitVec 64) Bool where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results b := [.scalar (.i32 (if b then 1 else 0))]
  pre x memory := ValidCall memory [⟨x.1, 56⟩] [⟨x.1, 56⟩]
  footprint x := [(x.1, 56)]
  post x initial final b := ValidCall final [⟨x.1, 56⟩] [⟨x.1, 56⟩] ∧
    b = !decide ((Gas.of ⟨x.1, 56⟩ initial).value < x.2) ∧
    Gas.of ⟨x.1, 56⟩ final = if (Gas.of ⟨x.1, 56⟩ initial).value < x.2 then Gas.of ⟨x.1, 56⟩ initial
      else { Gas.of ⟨x.1, 56⟩ initial with value := (Gas.of ⟨x.1, 56⟩ initial).value - x.2 }

set_option maxHeartbeats 0 in
theorem try_holds : tryContract.Holds Extracted.program 1 := by
  rintro ⟨r, cost⟩ memory valid
  dsimp only [tryContract] at valid
  obtain ⟨entered, enter⟩ := tryEntry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, 56)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 56⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 2 (all_goals (try (split <;> first
    | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [raw_holds, rawContract]
    | cil_contract_steps (snapshots := frame.snapshots) [raw_holds, rawContract])))
  · obtain ⟨-, callFramed, callValid, callGas⟩ := call
    refine ⟨callFramed, true, rfl, callValid, ?_, ?_⟩
    · have h := ‹cost ≤ _›
      simp only [Gas.of, BitVec.lt_def, BitVec.le_def] at h ⊢
      simp only [Bool.not_eq_true', decide_eq_false_iff_not, Nat.not_lt, true_eq_decide_iff] at *
      simp; omega
    · have h := ‹cost ≤ _›
      rw [callGas]
      simp only [Gas.of, BitVec.lt_def, BitVec.le_def] at h ⊢
      rw [if_neg (by omega)]
  · refine ⟨Confined.refl _ _, false, rfl, valid, ?_, ?_⟩
    · have h := ‹¬cost ≤ _›
      simp only [Gas.of, BitVec.lt_def, BitVec.le_def] at h ⊢
      simp; omega
    · have h := ‹¬cost ≤ _›
      simp only [Gas.of, BitVec.lt_def, BitVec.le_def] at h ⊢
      rw [if_pos (by omega)]

def contract : MethodContract (Reference × BitVec 64) Bool where
  args x := [.reference (.address x.1), .scalar (.i64 x.2)]
  results b := [.scalar (.i32 (if b then 1 else 0))]
  pre x memory := ValidCall memory [⟨x.1, 56⟩] [⟨x.1, 56⟩] ∧
    List.take 1 (List.drop 49 ((⟨x.1, 56⟩ : ArgumentView).bytes memory)) = [0]
  footprint x := [(x.1, 56)]
  post x initial final b := (b, Gas.of ⟨x.1, 56⟩ final) = (Gas.of ⟨x.1, 56⟩ initial).consumeStateGas x.2

/-- The precondition is satisfiable, with the shared pool. -/
example : contract.pre (fixtureRef 0, 100) policies := sharedPool_satisfiable

set_option maxHeartbeats 0 in
theorem holds : contract.Holds Extracted.program 0 := by
  rintro ⟨r, cost⟩ memory ⟨valid, independent⟩
  dsimp only at valid independent
  obtain ⟨h0, h1, entered, enter⟩ := entry.checked memory r cost valid.wellFormed
  have frame := enter.frame [(r, 56)]
  have old : r.allocation < memory.nextIdentity := valid.input_bound (input := ⟨r, 56⟩) (by simp)
  cil_contract_steps (snapshots := frame.snapshots) [enter.setup]
  iterate 6 (all_goals (try (first
    | (simp only [show (CIL.IntegerMath.max == CIL.IntegerMath.sign) = false from rfl,
        show (CIL.IntegerMath.min == CIL.IntegerMath.sign) = false from rfl,
        show decide (64 ≤ 32) = false from rfl, Bool.or_false, Bool.false_eq_true, ite_false,
        ite_true]
       first
        | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [try_holds, tryContract, spill_holds, spillContract]
        | cil_contract_steps (snapshots := frame.snapshots) [try_holds, tryContract, spill_holds, spillContract])
    | (split <;> first
        | cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [try_holds, tryContract, spill_holds, spillContract]
        | cil_contract_steps (snapshots := frame.snapshots) [try_holds, tryContract, spill_holds, spillContract]))))
  case _ =>
    exfalso
    apply ‹¬BitVec.ofNat 32 (byteNumber _) = 0#32›
    rw [independent]
    rfl
  · simp only [show (CIL.IntegerMath.min == CIL.IntegerMath.sign) = false from rfl,
        show decide (64 ≤ 32) = false from rfl, Bool.or_false, Bool.false_eq_true, ite_false,
        ite_true]
    obtain ⟨-, callFramed, callValid, callBool, callGas⟩ := lastCall
    cil_contract_steps (snapshots := ‹LocalSnapshots _ _ _›) [try_holds, tryContract, spill_holds, spillContract]
    refine ⟨frameConfined, true, rfl, ?_⟩
    dsimp only [contract]
    rw [Gas.of_below frameLeaveBelow _ old]
    have wb := fun {X : Memory} (h : MemoryBelow memory.nextIdentity memory X) o =>
      (⟨r, 56⟩ : ArgumentView).word_below h old o
    have notLt := ‹(!decide _) = true›
    have below := ‹BitVec.toInt (({ reference := r, width := 56 } : ArgumentView).word memory 8) < cost.toInt›
    dsimp only at callGas written written_1 written_2
    rw [if_neg (by simpa using notLt)] at callGas
    simp only [Gas.of, Gas.mk.injEq] at callGas
    obtain ⟨c0, c8, c16, c24, c32, c40⟩ := callGas
    have wp0 := word_after_write (view := ⟨r, 56⟩) written
    have wp0_0 := wp0 0 (by simp) (by omega)
    have wp0_8 := wp0 8 (by simp) (by omega)
    have wp0_16 := wp0 16 (by simp) (by omega)
    have wp0_24 := wp0 24 (by simp) (by omega)
    have wp0_32 := wp0 32 (by simp) (by omega)
    have wp0_40 := wp0 40 (by simp) (by omega)
    have wp1 := word_after_write (view := ⟨r, 56⟩) written_1
    have wp1_0 := wp1 0 (by simp) (by omega)
    have wp1_8 := wp1 8 (by simp) (by omega)
    have wp1_16 := wp1 16 (by simp) (by omega)
    have wp1_24 := wp1 24 (by simp) (by omega)
    have wp1_32 := wp1 32 (by simp) (by omega)
    have wp1_40 := wp1 40 (by simp) (by omega)
    have wp2 := word_after_write (view := ⟨r, 56⟩) written_2
    have wp2_0 := wp2 0 (by simp) (by omega)
    have wp2_8 := wp2 8 (by simp) (by omega)
    have wp2_16 := wp2 16 (by simp) (by omega)
    have wp2_24 := wp2 24 (by simp) (by omega)
    have wp2_32 := wp2 32 (by simp) (by omega)
    have wp2_40 := wp2 40 (by simp) (by omega)
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp only [Gas.consumeStateGas, Gas.of, Prod.mk.injEq, Gas.mk.injEq]
    simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, wp2_0, wp2_8, wp2_16, wp2_24, wp2_32, wp2_40, ite_true, ite_false, Nat.reduceEqDiff]
    simp only [c0, c8, c16, c24, c32, c40]
    simp (disch := assumption) only [wb] at *
    rw [if_neg (by omega), if_neg (by simpa using notLt)]
    rfl
  all_goals first | refine ⟨frameConfined, true, rfl, ?_⟩ | refine ⟨frameConfined, false, rfl, ?_⟩
  all_goals dsimp only [contract]
  all_goals rw [Gas.of_below frameLeaveBelow _ old]
  all_goals have wb := fun {X : Memory} (h : MemoryBelow memory.nextIdentity memory X) o =>
    (⟨r, 56⟩ : ArgumentView).word_below h old o
  · obtain ⟨-, -, -, -, callGas⟩ := lastCall
    have fails := ‹¬(!decide _) = true›
    have below := ‹BitVec.toInt (({ reference := r, width := 56 } : ArgumentView).word memory 8) < cost.toInt›
    dsimp only at callGas
    rw [if_pos (by simpa using fails)] at callGas
    rw [callGas]
    simp only [Gas.of] at fails ⊢
    simp (disch := assumption) only [wb] at fails ⊢
    simp only [Gas.consumeStateGas, Gas.of]
    rw [if_neg (by omega), if_pos (by simpa using fails)]
  · have enough := ‹¬BitVec.toInt (({ reference := r, width := 56 } : ArgumentView).word memory 8) < cost.toInt›
    have wp0 := word_after_write (view := ⟨r, 56⟩) written
    have wp0_0 := wp0 0 (by simp) (by omega)
    have wp0_8 := wp0 8 (by simp) (by omega)
    have wp0_16 := wp0 16 (by simp) (by omega)
    have wp0_24 := wp0 24 (by simp) (by omega)
    have wp0_32 := wp0 32 (by simp) (by omega)
    have wp0_40 := wp0 40 (by simp) (by omega)
    have wp1 := word_after_write (view := ⟨r, 56⟩) written_1
    have wp1_0 := wp1 0 (by simp) (by omega)
    have wp1_8 := wp1 8 (by simp) (by omega)
    have wp1_16 := wp1 16 (by simp) (by omega)
    have wp1_24 := wp1 24 (by simp) (by omega)
    have wp1_32 := wp1 32 (by simp) (by omega)
    have wp1_40 := wp1 40 (by simp) (by omega)
    simp only [word_zero, word_drop, offset4, offset5, offset6, Gas.of] at *
    simp only [Gas.consumeStateGas, Gas.of]
    rw [if_pos (by omega)]
    simp only [Prod.mk.injEq, Gas.mk.injEq, true_and]
    simp only [wp0_0, wp0_8, wp0_16, wp0_24, wp0_32, wp0_40, wp1_0, wp1_8, wp1_16, wp1_24, wp1_32, wp1_40, ite_true, ite_false, Nat.reduceEqDiff]
    simp (disch := assumption) only [wb]
    refine ⟨?_, ?_, ?_, ?_, ?_, ?_⟩ <;> first | trivial | rfl

/-- `TryConsumeStateGas` on a shared state pool charges the reservoir, then spills to execution gas, exactly as `Gas.consumeStateGas`, returning whether it succeeded. -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end GasPolicyProof.TryConsumeStateGas
