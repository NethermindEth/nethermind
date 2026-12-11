-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import Nethermind.Evm.Precompiles.Bls12381.Gates.Carry.Steps

/-! `Bls12381Affine.Negate` meets `negateContract`: it negates the seven limbs in place and calls
    `Carry`, through `carryContract` alone. -/

namespace Bls12381Proof.Negate
open CIL.Safety
open CIL (W32 W64)
open Bls12381Proof.Carry (carryIndex)

bind_method negateIndex negateBody :=
  "System.Void Nethermind.Evm.Precompiles.Bls12381Affine::Negate(System.Int64*)"
bind_call carrySite := carryIndex from negateBody

bind_entry entry (initial : Memory) (base : Reference) (formed : initial.WellFormed) :=
  negateBody with [.reference (.address base)] from initial allocating formed
bind_loop loop := negateBody

/-- The loop index, held by the frame's only local, with the frame facts over the seven limbs. -/
private abbrev State (initial : Memory) (base home : Reference) :=
  FrameState [(base, 8 * 7)] initial [.word32] W32 (fun _ => [.bytes .word32 home])
    fun k => [some (.i32 k)]

/-- The loop test `i < 7`. -/
bind_cutpoint header (initial : Memory) (base home : Reference) (state : State initial base home) :=
  negateBody at loop.latch matching (· matches .blt _)
  with entry.frame initial home, [.scalar (.i32 7), .scalar (.i32 state.values)], state.memory

/-- The loop negates each limb in place, then `Carry` runs, and nothing else is written. -/
theorem run (initial : Memory) (base : Reference) (limbs : List W64) (formed : initial.WellFormed)
    (valid : form initial base = .ok base) (seven : limbs.length = 7)
    (contents : Contents initial base 8 limbs) (writable : Writable initial base 8 0 7) :
    ∃ fuel final values, invoke Extracted.program fuel negateIndex [.reference (.address base)]
      initial = .ok (final, values) ∧ values = [] ∧ Contents final base 8 (negate limbs) ∧
        Confined [(base, 8 * 7)] initial final := by
  obtain ⟨home, entered, enter⟩ := entry.checked initial base formed
  have old := formed.form_bound valid
  refine invoke_loop_satisfies negateIndex.found (by cil_checked_side [valid]) enter.setup
    (header initial base home)
    (post := fun final values => values = [] ∧ Contents final base 8 (negate limbs) ∧
      Confined [(base, 8 * 7)] initial final)
    (fun s => s.values.toNat ≤ 7 ∧ Contents s.memory base 8 (negateUpTo limbs s.values.toNat) ∧
      Writable s.memory base 8 0 7)
    (fun s => 7 - s.values.toNat) (fun start => ?_) ?_
  · have atEntry := contents.after_confined (enter.frame []).confined formed (by simp)
    cil_loop_recurse start 0#32
    case invariant => exact ⟨by simp, by simpa [negateUpTo] using atEntry, writable⟩
  rintro ⟨k, m, frame⟩ ⟨bounded, current, room⟩ recurse
  dsimp only at bounded current room
  by_cases exit : k.toNat = 7
  · obtain rfl : k = 7#32 := BitVec.eq_of_toNat_eq exit
    have stays : ¬ (7#32).toInt < (7#32).toInt := Int.lt_irrefl _
    cil_loop_advance [stays]
    cil_loop_call Bls12381Proof.Carry.holds (base, negateUpTo limbs 7) at carrySite
    case precondition.carryIndex =>
      exact ⟨frame.wellFormed, frame.form valid old, by simp [negateUpTo, seven], current, room⟩
    obtain ⟨carried, -⟩ := returned
    cil_loop_finish
    exact carried
  · have lower : k.toNat < 7 := by omega
    have lt : k.toInt < (7#32).toInt := int_lt (by decide) (by simpa using lower)
    have length : (negateUpTo limbs k.toNat).length = 7 := by simp [negateUpTo, seven]; omega
    have inside : k.toNat < limbs.length := by omega
    have hx := negateUpTo_at limbs k.toNat inside
    have baseForm := frame.form valid old
    have accessThis : access m (base.element 8 k.toNat) 8 1 true = .ok () := by
      simpa using room k.toNat (by omega)
    have address := add_byte_element frame.wellFormed baseForm (by omega) accessThis
    have load := current.load_word hx
    obtain ⟨m1, written⟩ := write_succeeds (bytes := numberBytes (-limbs[k.toNat]).toNat 8)
      (by simpa [numberBytes_length] using accessThis)
    have member : (base, 8 * 7) ∈ [(base, 8 * 7)] := List.mem_singleton_self _
    have frame1 := frame.write_element written member lower old
    have succ : (k + 1).toNat = k.toNat + 1 := toNat_succ (count := 7#32) (by simpa using lower)
    cil_loop_recurse recurse (k + 1) [lt, address, load, step_stind_i8_of_write written]
    all_goals simp only [succ]
    case invariant =>
      refine ⟨by omega, ?_, writable⟩
      rw [negateUpTo_succ limbs k.toNat inside]
      exact (current.write_element written).after_below storedBelow old
    case measure => omega

theorem correctness : negateContract.Holds Extracted.program negateIndex := by
  rintro ⟨base, limbs⟩ initial ⟨formed, valid, seven, contents, writable⟩
  obtain ⟨fuel, final, values, ran, rfl, negated, confined⟩ :=
    run initial base limbs formed valid seven contents writable
  exact ⟨fuel, _, ran, confined, (), rfl, negated, negate_spec seven⟩
#print axioms correctness

end Bls12381Proof.Negate
