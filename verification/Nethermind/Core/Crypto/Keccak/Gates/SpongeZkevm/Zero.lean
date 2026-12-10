import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Lanes

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- A word store just past a run extends that run's contents by the stored word. -/
theorem Contents.snoc_write {m after : Memory} {base r : Reference} {xs : List (BitVec 64)}
    {x : BitVec 64} (contents : Contents m base 8 xs)
    (written : write m r (numberBytes x.toNat 8) 1 = .ok after)
    (same : r.allocation = base.allocation) (next : r.offset = base.offset + 8 * xs.length) :
    Contents after base 8 (xs ++ [x]) := by
  have place : r = base.element 8 xs.length := by
    cases r; simp only [Reference.element] at same next ⊢; rw [same, next]
  subst place
  refine Contents.append.mpr ⟨contents.after_write_apart written ?_, ?_⟩
  · have := base.element_run_apart 8 (first := 0) (left := xs.length) (second := xs.length)
      (right := 1) (Or.inl (by omega))
    simpa [numberBytes_length] using this
  · exact Contents.singleton.mpr
      (write_readback_of_len written (numberBytes_length _ _))

/-- A write inside the state buffer extends a run confined to it. -/
theorem confined_state_write {first middle last : Memory} {state r : Reference} {width : Nat}
    {bytes : List (BitVec 8)} (left : Confined [(state, width)] first middle)
    (written : write middle r bytes 1 = .ok last) (same : r.allocation = state.allocation)
    (low : state.offset ≤ r.offset) (high : r.offset + bytes.length ≤ state.offset + width) :
    Confined [(state, width)] first last :=
  left.trans_write_within written ⟨_, List.mem_singleton_self _, same, low, high⟩

bind_method zeroCapacity zeroCapacityBody :=
  "System.Void Nethermind.Core.Crypto.KeccakHash::ZeroCapacity(System.UInt64&)"

def zeroCapacityContract : MethodContract Reference where
  args state := [.reference (.address state)]
  pre state m := ValidCall m [] [⟨state, 200⟩]
  footprint state := [(state.element 8 17, 64)]
  post state _ final values := values = [] ∧ ValidCall final [] [⟨state, 200⟩] ∧
    Contents final (state.element 8 17) 8 (List.replicate 8 0)

theorem zeroCapacity_holds : zeroCapacityContract.Holds Extracted.program zeroCapacity := by
  intro state memory valid
  dsimp only [zeroCapacityContract] at valid ⊢
  cil_contract_steps [zisk_holds, flagOff, valid]
  refine ⟨?_, _, rfl, rfl, storedCall_7, ?_⟩
  · refine confined_state_write (confined_state_write (confined_state_write
      (confined_state_write (confined_state_write (confined_state_write (confined_state_write
      (confined_state_write (Confined.refl _ _) written ?_ ?_ ?_) written_1 ?_ ?_ ?_)
      written_2 ?_ ?_ ?_) written_3 ?_ ?_ ?_) written_4 ?_ ?_ ?_) written_5 ?_ ?_ ?_)
      written_6 ?_ ?_ ?_) written_7 ?_ ?_ ?_ <;> simp [numberBytes_length] <;> omega
  · have run := Contents.snoc_write (Contents.snoc_write (Contents.snoc_write
      (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write
      (Contents.snoc_write (Contents.nil (m := memory) (base := state.element 8 17))
      written ?_ ?_) written_1 ?_ ?_) written_2 ?_ ?_) written_3 ?_ ?_) written_4 ?_ ?_)
      written_5 ?_ ?_) written_6 ?_ ?_) written_7 ?_ ?_
    · exact run
    all_goals simp <;> omega

bind_method zeroState zeroStateBody :=
  "System.Void Nethermind.Core.Crypto.KeccakHash::ZeroState(System.UInt64&)"

def zeroStateContract : MethodContract Reference where
  args state := [.reference (.address state)]
  pre state m := ValidCall m [] [⟨state, 200⟩]
  footprint state := [(state, 200)]
  post state _ final values := values = [] ∧ ValidCall final [] [⟨state, 200⟩] ∧
    Contents final state 8 (List.replicate 25 0)

theorem zeroState_holds : zeroStateContract.Holds Extracted.program zeroState := by
  intro state memory valid
  dsimp only [zeroStateContract] at valid ⊢
  cil_contract_steps [zisk_holds, flagOff, zeroCapacity_holds, zeroCapacityContract, valid]
  obtain ⟨-, framed, rfl, validAfter, capacity⟩ := call_1
  have zeroed : Confined [(state, 200)] memory stored_16 := by
    refine (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (confined_state_write (Confined.refl _ _) written ?_ ?_ ?_) written_1 ?_ ?_ ?_) written_2 ?_ ?_ ?_) written_3 ?_ ?_ ?_) written_4 ?_ ?_ ?_) written_5 ?_ ?_ ?_) written_6 ?_ ?_ ?_) written_7 ?_ ?_ ?_) written_8 ?_ ?_ ?_) written_9 ?_ ?_ ?_) written_10 ?_ ?_ ?_) written_11 ?_ ?_ ?_) written_12 ?_ ?_ ?_) written_13 ?_ ?_ ?_) written_14 ?_ ?_ ?_) written_15 ?_ ?_ ?_) written_16 ?_ ?_ ?_) <;> simp [numberBytes_length] <;> try omega
  have lanes : Contents stored_16 state 8 (List.replicate 17 0) := by
    refine (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.snoc_write (Contents.nil (m := memory) (base := state)) written ?_ ?_) written_1 ?_ ?_) written_2 ?_ ?_) written_3 ?_ ?_) written_4 ?_ ?_) written_5 ?_ ?_) written_6 ?_ ?_) written_7 ?_ ?_) written_8 ?_ ?_) written_9 ?_ ?_) written_10 ?_ ?_) written_11 ?_ ?_) written_12 ?_ ?_) written_13 ?_ ?_) written_14 ?_ ?_) written_15 ?_ ?_) written_16 ?_ ?_) <;> simp <;> try omega
  refine ⟨zeroed.trans (framed.widen_within fun _ member => ?_), _, rfl, rfl, validAfter, ?_⟩
  · rw [List.mem_singleton.mp member]
    exact ⟨_, List.mem_singleton_self _, rfl, by simp, by simp⟩
  · have kept := lanes.after_confined framed storedCall_16.1 fun entry member => by
      rw [List.mem_singleton.mp member]; simp [Apart]
    rw [show List.replicate 25 (0 : BitVec 64) = List.replicate 17 0 ++ List.replicate 8 0 from rfl]
    exact Contents.append.mpr ⟨kept, by rw [List.length_replicate]; exact capacity⟩

end KeccakProof.SpongeZkevm.Gate
