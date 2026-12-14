import CIL.Safety.CallingFields
import CIL.Safety.WriteEffects
import CIL.Safety.TupleDivision

/-! The words of a by-reference struct after eight-byte stores into it. -/

namespace GasPolicyProof
open CIL.Safety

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

end GasPolicyProof
