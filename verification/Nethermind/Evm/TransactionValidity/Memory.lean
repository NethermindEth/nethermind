-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import CIL.Safety.CallingFields
import CIL.Safety.CallingTransport
import CIL.Safety.WriteEffects
import CIL.Safety.TupleDivision

/-! What a by-reference argument holds after the stores the gates make into it. -/

namespace TxValidityProof
open CIL.Safety

/-- After a store of `bytes` at `reference`, the view over them reads them back. -/
theorem bytes_after_write {memory after : Memory} {reference : Reference}
    {bytes : List (BitVec 8)} {alignment : Nat}
    (written : write memory reference bytes alignment = .ok after) :
    (⟨reference, bytes.length⟩ : ArgumentView).bytes after = bytes := by
  apply List.ext_getElem
  · simp [ArgumentView.bytes]
  · intro i h1 h2
    simp only [ArgumentView.bytes, List.getElem_map, List.getElem_range]
    rw [write_cells_eq written]
    simp [List.getElem?_eq_getElem h2]

/-- A caller's one-byte output stays writable in any later memory that keeps the caller's
    storage, so a store of one byte into it succeeds. -/
theorem write_out_byte {memory current : Memory} {r : Reference}
    (valid : ValidCall memory [] [⟨r, 1⟩]) (below : MemoryBelow memory.nextIdentity memory current)
    (formed : current.WellFormed) (value : Nat) :
    ∃ after, write current r (numberBytes value 1) 1 = .ok after :=
  write_succeeds (by
    rw [numberBytes_length]
    exact (valid.after_memoryBelow below formed).writable ⟨r, 1⟩ (by simp))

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

end TxValidityProof
