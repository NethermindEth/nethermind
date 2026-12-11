-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.Safety.CallingFields
import CIL.Safety.WriteEffects
import CIL.Safety.TupleDivision
import CIL.Safety.MethodContract
import CIL.Safety.FixtureMemory
import Nethermind.Evm.Gas.Model

/-!
# `EthereumGasPolicy` and `ulong` arguments by reference

The words of a by-reference argument after eight-byte stores into it or a call that leaves it
alone, and the `EthereumGasPolicy` fields that the gates read and write.
-/

namespace EvmGasProof
open CIL.Safety

/-- The bytes of an `EthereumGasPolicy`: seven eight-byte words. A macro rather than a definition, so
    the terms the gate tactics see keep the literal. -/
macro "policyBytes" : term => `(56)

/-- `policyBytes` is the seven words of `Policy`. -/
theorem policyBytes_eq : (policyBytes : Nat) = 7 * 8 := rfl

theorem bytes_window (view : ArgumentView) (memory : Memory) (offset : Nat)
    (inside : offset + 8 ≤ view.width) :
    ((view.bytes memory).drop offset).take 8 =
      (List.range 8).map fun i =>
        (memory.cells view.reference.allocation (view.reference.offset + offset + i)).bits := by
  apply List.ext_getElem
  · simp [ArgumentView.bytes]; omega
  · intro i h1 h2
    simp only [ArgumentView.bytes, List.getElem_take, List.getElem_drop, List.getElem_map,
      List.getElem_range]
    simp only [List.length_take, List.length_drop, List.length_map, List.length_range] at h1
    rw [Nat.add_assoc]

/-- After an eight-byte store of `word` at byte `at'` of a view, the view's word there is `word`,
    and its words at other aligned offsets are unchanged. -/
theorem word_after_write {memory after : Memory} {view : ArgumentView} {word : CIL.W64}
    {at' : Nat}
    (written : write memory { view.reference with offset := view.reference.offset + at' }
      (numberBytes word.toNat 8) 1 = .ok after)
    (offset : Nat) (inside : offset + 8 ≤ view.width)
    (apart : offset = at' ∨ offset + 8 ≤ at' ∨ at' + 8 ≤ offset) :
    view.word after offset = if offset = at' then word else view.word memory offset := by
  rw [ArgumentView.word_eq, ArgumentView.word_eq, bytes_window _ _ _ inside,
    bytes_window _ _ _ inside]
  split
  · subst offset
    have cells : ∀ i (hi : i < 8), (after.cells view.reference.allocation
        (view.reference.offset + at' + i)).bits =
          (numberBytes word.toNat 8)[i]'(by simp [numberBytes]; omega) := by
      intro i hi
      rw [write_cells_eq written]
      simp only [true_and, show view.reference.offset + at' ≤ view.reference.offset + at' + i by omega,
        ite_true, show view.reference.offset + at' + i - (view.reference.offset + at') = i by omega]
      have : i < (numberBytes word.toNat 8).length := by simp [numberBytes]; omega
      rw [List.getElem?_eq_getElem this]
    have : (List.range 8).map (fun i => (after.cells view.reference.allocation
        (view.reference.offset + at' + i)).bits) = numberBytes word.toNat 8 := by
      apply List.ext_getElem
      · simp [numberBytes]
      · intro i h1 h2
        simp only [List.getElem_map, List.getElem_range]
        rw [cells i (by simpa using h1)]
    rw [this, byteNumber_numberBytes_word]
    simp
  · congr 2
    apply List.map_congr_left
    intro i hi
    simp only [List.mem_range] at hi
    rw [write_word_outside written]
    simp only [OutsideWord]
    omega

/-- An eight-byte store into another struct leaves the words of `view` unchanged. -/
theorem word_after_write_apart {memory after : Memory} {view : ArgumentView} {target : Reference}
    {word : CIL.W64} (written : write memory target (numberBytes word.toNat 8) 1 = .ok after)
    (apart : view.reference.allocation ≠ target.allocation ∨
      view.reference.offset + view.width ≤ target.offset ∨
      target.offset + 8 ≤ view.reference.offset)
    (offset : Nat) (inside : offset + 8 ≤ view.width) :
    view.word after offset = view.word memory offset := by
  rw [ArgumentView.word_eq, ArgumentView.word_eq, bytes_window _ _ _ inside,
    bytes_window _ _ _ inside]
  congr 2
  apply List.map_congr_left
  intro i hi
  simp only [List.mem_range] at hi
  rw [write_word_outside written]
  simp only [OutsideWord]
  rcases apart with h | h | h
  · exact Or.inl h
  · exact Or.inr (Or.inl (by omega))
  · exact Or.inr (Or.inr (by omega))

/-- After an eight-byte store at a `ulong` passed by reference, the reference holds the word. -/
theorem word_after_store {memory after : Memory} {target : Reference} {word : CIL.W64}
    (written : write memory target (numberBytes word.toNat 8) 1 = .ok after) :
    (⟨target, 8⟩ : ArgumentView).word after 0 = word := by
  have shifted : write memory { target with offset := target.offset + 0 }
      (numberBytes word.toNat 8) 1 = .ok after := written
  have stored := word_after_write (view := ⟨target, 8⟩) shifted 0 (by simp) (Or.inl rfl)
  simpa using stored

/-- A call confined to `footprint` leaves the words of a view that lie outside it. -/
theorem word_after_confined {footprint : List (Reference × Nat)} {before after : Memory}
    (framed : Confined footprint before after) {view : ArgumentView}
    (old : view.reference.allocation < before.nextIdentity) (offset : Nat)
    (inside : offset + 8 ≤ view.width)
    (outside : ∀ i, i < 8 →
      Outside footprint view.reference.allocation (view.reference.offset + offset + i)) :
    view.word after offset = view.word before offset := by
  have same : ((List.range 8).map fun i =>
      (after.cells view.reference.allocation (view.reference.offset + offset + i)).bits) =
      (List.range 8).map fun i =>
        (before.cells view.reference.allocation (view.reference.offset + offset + i)).bits :=
    List.map_congr_left fun i hi => by
      rw [List.mem_range] at hi
      rw [framed.cells _ old _ (outside i hi)]
  rw [ArgumentView.word_eq, ArgumentView.word_eq, bytes_window _ _ _ inside,
    bytes_window _ _ _ inside, same]

/-- The fields of the `EthereumGasPolicy` that `view` holds in `memory`. -/
def Policy.of (view : ArgumentView) (memory : Memory) : Policy :=
  ⟨view.word memory 0, view.word memory 8, view.word memory 16, view.word memory 24,
    view.word memory 32, view.word memory 40, view.word memory 48⟩

/-- The stepper's form of the word at offset 0. -/
theorem word_zero (view : ArgumentView) (memory : Memory) :
    BitVec.ofNat 64 (byteNumber ((view.bytes memory).take 8)) = view.word memory 0 := by
  rw [ArgumentView.word_eq, List.drop_zero]

/-- The stepper's form of the word at a later offset. -/
theorem word_drop (view : ArgumentView) (memory : Memory) (offset : Nat) :
    BitVec.ofNat 64 (byteNumber (((view.bytes memory).drop offset).take 8)) =
      view.word memory offset :=
  (ArgumentView.word_eq _ _ _).symm

/-- The fields after memory kept below a watermark are the fields before. -/
theorem Policy.of_below {watermark : Nat} {before after : Memory}
    (preserved : MemoryBelow watermark before after) (view : ArgumentView)
    (old : view.reference.allocation < watermark) :
    Policy.of view after = Policy.of view before := by
  simp only [Policy.of, view.word_below preserved old]

/-- After an eight-byte store at an aligned byte `at'` of a view, each of its fields is the stored
    word if the store landed on it and is unchanged otherwise. -/
theorem Policy.words_after_write {memory after : Memory} {view : ArgumentView} {word : CIL.W64}
    {at' : Nat}
    (written : write memory { view.reference with offset := view.reference.offset + at' }
      (numberBytes word.toNat 8) 1 = .ok after)
    (aligned : at' % 8 = 0 := by omega) (wide : policyBytes ≤ view.width := by first | exact Nat.le_refl _ | simp) :
    view.word after 0 = (if 0 = at' then word else view.word memory 0) ∧
    view.word after 8 = (if 8 = at' then word else view.word memory 8) ∧
    view.word after 16 = (if 16 = at' then word else view.word memory 16) ∧
    view.word after 24 = (if 24 = at' then word else view.word memory 24) ∧
    view.word after 32 = (if 32 = at' then word else view.word memory 32) ∧
    view.word after 40 = (if 40 = at' then word else view.word memory 40) ∧
    view.word after 48 = (if 48 = at' then word else view.word memory 48) := by
  refine ⟨?_, ?_, ?_, ?_, ?_, ?_, ?_⟩ <;> exact word_after_write written _ (by omega) (by omega)

/-- An eight-byte store apart from a view leaves each of its fields unchanged. -/
theorem Policy.of_after_write_apart {memory after : Memory} {view : ArgumentView}
    {target : Reference} {word : CIL.W64}
    (written : write memory target (numberBytes word.toNat 8) 1 = .ok after)
    (apart : view.reference.allocation ≠ target.allocation ∨
      view.reference.offset + view.width ≤ target.offset ∨
      target.offset + 8 ≤ view.reference.offset)
    (wide : policyBytes ≤ view.width := by first | exact Nat.le_refl _ | simp) :
    Policy.of view after = Policy.of view memory := by
  simp only [Policy.of, word_after_write_apart written apart 0 (by omega),
    word_after_write_apart written apart 8 (by omega), word_after_write_apart written apart 16 (by omega),
    word_after_write_apart written apart 24 (by omega), word_after_write_apart written apart 32 (by omega),
    word_after_write_apart written apart 40 (by omega),
    word_after_write_apart written apart 48 (by omega)]

/-- A call confined to an empty footprint leaves each field unchanged. -/
theorem Policy.of_after_confined_nil {before after : Memory} (framed : Confined [] before after)
    {view : ArgumentView} (old : view.reference.allocation < before.nextIdentity)
    (wide : policyBytes ≤ view.width := by first | exact Nat.le_refl _ | simp) :
    Policy.of view after = Policy.of view before := by
  have kept := fun o (inside : o + 8 ≤ view.width) =>
    word_after_confined framed old o inside (fun _ _ => by simp)
  simp only [Policy.of, kept 0 (by omega), kept 8 (by omega), kept 16 (by omega), kept 24 (by omega),
    kept 32 (by omega), kept 40 (by omega), kept 48 (by omega)]

/-- The stepper names the fields at 32 and 40 by their index among the seven words. -/
theorem offset4 : 8 * ((4 : Fin 7) : Nat) = 32 := rfl
theorem offset5 : 8 * ((5 : Fin 7) : Nat) = 40 := rfl
theorem offset6 : 8 * ((6 : Fin 7) : Nat) = 48 := rfl

/-- A `ulong` passed by reference at `c` that shares no byte with the policy at `r`. -/
def Apart (c r : Reference) : Prop :=
  c.allocation ≠ r.allocation ∨ c.offset + 8 ≤ r.offset ∨ r.offset + policyBytes ≤ c.offset

/-- The policy lies apart from a store into an `Apart` `ulong`. -/
theorem Apart.policy {c r : Reference} (apart : Apart c r) :
    r.allocation ≠ c.allocation ∨ r.offset + policyBytes ≤ c.offset ∨ c.offset + 8 ≤ r.offset := by
  rcases apart with h | h | h
  · exact Or.inl (Ne.symm h)
  · exact Or.inr (Or.inr h)
  · exact Or.inr (Or.inl h)

/-- The bytes of an `Apart` `ulong` lie outside a call confined to the policy. -/
theorem Apart.outside {c r : Reference} (apart : Apart c r) (i : Nat) (small : i < 8) :
    Outside [(r, policyBytes)] c.allocation (c.offset + 0 + i) := by
  intro entry member
  simp only [List.mem_singleton] at member
  subst member
  dsimp only
  rcases apart with h | h | h
  · exact Or.inl h
  · exact Or.inr (Or.inl (by omega))
  · exact Or.inr (Or.inr (by omega))

/-- A caller memory holding a zeroed policy and a separate `ulong`. -/
def policyAndWord : Memory := fixtureMemory policyBytes [[], []]

/-- The gates' precondition is satisfiable: a policy and a `ulong` in separate allocations. -/
theorem apart_satisfiable :
    ValidCall policyAndWord [⟨fixtureRef 0, policyBytes⟩] [⟨fixtureRef 0, policyBytes⟩, ⟨fixtureRef 1, 8⟩] ∧
      Apart (fixtureRef 1) (fixtureRef 0) :=
  ⟨fixtureMemory_validCall policyBytes _ _ _, .inl (by decide)⟩

/-- The one-policy precondition is satisfiable. -/
theorem policy_satisfiable : ValidCall policyAndWord [⟨fixtureRef 0, policyBytes⟩] [⟨fixtureRef 0, policyBytes⟩] :=
  fixtureMemory_validCall policyBytes _ _ _

end EvmGasProof
