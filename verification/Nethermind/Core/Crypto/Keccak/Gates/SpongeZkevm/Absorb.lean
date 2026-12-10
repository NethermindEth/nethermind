import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Lanes

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- A method that keeps caller memory, stores one word and leaves its frame is confined to that
    word and keeps the caller's views valid. -/
theorem leave_after_store {body : CIL.Method} {args : List Value} {memory entered stored after : Memory}
    {frame : Frame} {inputs outputs : List ArgumentView} {target : Reference} {word : W64}
    (setup : enterFrame body args memory = .ok (frame, entered))
    (walk : MemoryBelow memory.nextIdentity memory stored)
    (grown : entered.nextIdentity ≤ stored.nextIdentity)
    (valid : ValidCall memory inputs outputs) (validAfter : ValidCall after inputs outputs)
    (written : write stored target (numberBytes word.toNat 8) 1 = .ok after) :
    Confined [(target, 8)] memory (leaveFrame frame after) ∧
      ValidCall (leaveFrame frame after) inputs outputs ∧
      MemoryBelow memory.nextIdentity after (leaveFrame frame after) := by
  have fresh := enterFrame_fresh _ _ _ _ _ setup
  have kept := leaveFrame_preserves_memory_below_of_enterFrame setup (updated := after)
  have retained := kept.accessBelow
  refine ⟨Confined.write_after_below_leaveFrame walk (Nat.le_trans fresh.1.next grown) written
      (numberBytes_length _ _) fun id member => (fresh.2 id member).1,
    ⟨leaveFrame_preserves_wellFormed _ _ validAfter.wellFormed, fun input member => ?_,
      fun output member => ?_⟩, kept⟩
  · obtain ⟨bytes, loaded⟩ := validAfter.readable input member
    exact retained.readable loaded (valid.input_bound member)
  · exact retained.access (validAfter.writable output member) (valid.output_bound member)

bind_method absorbLane absorbLaneBody :=
  "System.Void Nethermind.Core.Crypto.KeccakHash::AbsorbLane(System.UInt64&,System.Byte*,System.UIntPtr,System.Boolean)"

/-- Input: state, lanes, data, data length, lane index, whether to overwrite. -/
def absorbLaneContract : MethodContract (Reference × List (BitVec 64) × Reference × Nat × Nat × Bool) where
  args x := [.reference (.address x.1), .reference (.address x.2.2.1),
    .scalar (.i64 (BitVec.ofNat 64 x.2.2.2.2.1)), .scalar (.i32 (if x.2.2.2.2.2 then 1 else 0))]
  pre x m := x.2.2.2.2.1 < 17 ∧ 8 * x.2.2.2.2.1 + 8 ≤ x.2.2.2.1 ∧ x.2.1.length = 25 ∧
    ValidCall m [⟨x.2.2.1, x.2.2.2.1⟩] [⟨x.1, 200⟩] ∧ Contents m x.1 8 x.2.1
  footprint x := [(x.1.element 8 x.2.2.2.2.1, 8)]
  post x initial final values := values = [] ∧
    ValidCall final [⟨x.2.2.1, x.2.2.2.1⟩] [⟨x.1, 200⟩] ∧
    Contents final x.1 8 (x.2.1.set x.2.2.2.2.1
      (let w := ArgumentView.word ⟨x.2.2.1, x.2.2.2.1⟩ initial (8 * x.2.2.2.2.1)
       if x.2.2.2.2.2 then w else x.2.1[x.2.2.2.2.1]! ^^^ w))

theorem absorbLane_holds : absorbLaneContract.Holds Extracted.program absorbLane := by
  rintro ⟨state, xs, data, length, index, zero⟩ memory ⟨lane, inside, sized, valid, contents⟩
  dsimp only at lane inside sized valid contents ⊢
  have dataForm := valid.input_offset_formed ⟨data, length⟩ (by simp) 0 (by simp; omega)
  simp only [Nat.add_zero] at dataForm
  have stateForm := valid.output_offset_formed ⟨state, 200⟩ (by simp) 0 (by simp)
  simp only [Nat.add_zero] at stateForm
  cases zero
  all_goals
    cil_contract_steps (snapshots := LocalSnapshots.empty _ _)
      [readLane_holds, readLaneContract, valid, inside, dataForm, stateForm]
    obtain ⟨frame', entered', setup, homes, -, -⟩ := numeric_frame_setup Extracted.method10
      [⟨.word64, .i64 0, 0, rfl⟩] (by decide) (by decide) (by decide) (by decide) memory
      _ valid.1
    rw [entrySetup] at setup
    cases setup
    cil_contract_steps (snapshots := ‹LocalSnapshots entered frame.locals _›)
      [readLane_holds, readLaneContract, valid, inside, dataForm, stateForm, homes]
    have validLocal := valid.after_below walkBelow.accessBelow (Nat.le_refl _) localFormed
    have added := validLocal.output_element_add ⟨state, 200⟩ (by simp) 8 index (by decide)
      (by simp; omega)
    have lanes := contents.after_below walkBelow (valid.output_bound (output := ⟨state, 200⟩)
      (by simp))
    have loaded := lanes index xs[index] (by simp)
    simp only [Reference.element] at added loaded
    rw [show BitVec.ofNat 64 index = BitVec.ofInt 64 ((BitVec.ofNat 64 index).toNat : Int) by
      rw [BitVec.toNat_ofNat, Nat.mod_eq_of_lt (by omega : index < 2 ^ 64), BitVec.ofInt_natCast]]
      at added
  · obtain ⟨after, -, written, -, validAfter⟩ := validLocal.store_word ⟨state, 200⟩
      (by simp) (8 * index) (by simp; omega)
      (xs[index] ^^^ ArgumentView.word ⟨data, length⟩ memory (8 * index))
    simp only at written
    have stored := step_stind_i8_of_write written
    cil_contract_steps (snapshots := localSnapshots) [validLocal, added, loaded, homes, stored]
    obtain ⟨confined, validFinal, kept⟩ :=
      leave_after_store entrySetup walkBelow localGrown valid validAfter written
    refine ⟨confined, _, rfl, rfl, validFinal, ?_⟩
    have pick : xs[index]! = xs[index] := by simp [List.getElem?_eq_getElem (show index < xs.length by omega)]
    simp only [pick, Bool.false_eq_true, ite_false]
    exact (lanes.write_element written).after_below kept
      (valid.output_bound (output := ⟨state, 200⟩) (by simp))
  · obtain ⟨after, -, written, -, validAfter⟩ := validLocal.store_word ⟨state, 200⟩
      (by simp) (8 * index) (by simp; omega) (ArgumentView.word ⟨data, length⟩ memory (8 * index))
    simp only at written
    have stored := step_stind_i8_of_write written
    cil_contract_steps (snapshots := localSnapshots) [validLocal, added, loaded, homes, stored]
    obtain ⟨confined, validFinal, kept⟩ :=
      leave_after_store entrySetup walkBelow localGrown valid validAfter written
    refine ⟨confined, _, rfl, rfl, validFinal, ?_⟩
    simp only [ite_true]
    exact (lanes.write_element written).after_below kept
      (valid.output_bound (output := ⟨state, 200⟩) (by simp))

end KeccakProof.SpongeZkevm.Gate
