-- SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
-- SPDX-License-Identifier: LGPL-3.0-only

import Extracted
import CIL.Verification
import CIL.MethodIdentity
import CIL.StructuralLabels
import CIL.Safety.LoopScaffold
import Nethermind.Evm.Precompiles.Bls12381.Limbs

/-! `Bls12381Affine.Carry` meets `carryContract` in any extraction that contains it: it is found by
    signature, so the `Carry` and `Negate` gates share this proof. -/

namespace Bls12381Proof.Carry
open CIL.Safety
open CIL (W32 W64)

bind_method carryIndex carryBody :=
  "System.Void Nethermind.Evm.Precompiles.Bls12381Affine::Carry(System.Int64*)"

bind_entry entry (initial : Memory) (base : Reference) (formed : initial.WellFormed) :=
  carryBody with [.reference (.address base)] from initial allocating formed
bind_loop loop := carryBody

/-- The loop index, held by the frame's only local, with the frame facts over the seven limbs. -/
private abbrev State (initial : Memory) (base home : Reference) :=
  FrameState [(base, 8 * 7)] initial [.word32] W32 (fun _ => [.bytes .word32 home])
    fun k => [some (.i32 k)]

/-- The loop test `i < 6`. -/
bind_cutpoint header (initial : Memory) (base home : Reference) (state : State initial base home) :=
  carryBody at loop.latch matching (· matches .blt _)
  with entry.frame initial home, [.scalar (.i32 6), .scalar (.i32 state.values)], state.memory

/-- The loop runs `carryAt` for `i = 0 .. 5` on the limbs in place and writes nothing else. -/
theorem run (initial : Memory) (base : Reference) (limbs : List W64) (formed : initial.WellFormed)
    (valid : form initial base = .ok base) (seven : limbs.length = 7)
    (contents : Contents initial base 8 limbs) (writable : Writable initial base 8 0 7) :
    ∃ fuel final values, invoke Extracted.program fuel carryIndex [.reference (.address base)]
      initial = .ok (final, values) ∧ values = [] ∧ Contents final base 8 (carryUpTo limbs 6) ∧
        Confined [(base, 8 * 7)] initial final := by
  obtain ⟨home, entered, enter⟩ := entry.checked initial base formed
  have old := formed.form_bound valid
  refine invoke_loop_satisfies carryIndex.found (by cil_checked_side [valid]) enter.setup
    (header initial base home)
    (post := fun final values => values = [] ∧ Contents final base 8 (carryUpTo limbs 6) ∧
      Confined [(base, 8 * 7)] initial final)
    (fun s => s.values.toNat ≤ 6 ∧ Contents s.memory base 8 (carryUpTo limbs s.values.toNat) ∧
      Writable s.memory base 8 0 7)
    (fun s => 6 - s.values.toNat) (fun start => ?_) ?_
  · have atEntry := contents.after_confined (enter.frame []).confined formed (by simp)
    cil_loop_recurse start 0#32
    case invariant => exact ⟨by simp, by simpa [carryUpTo] using atEntry,
      writable⟩
  rintro ⟨k, m, frame⟩ ⟨bounded, current, room⟩ recurse
  dsimp only at bounded current room
  by_cases exit : k.toNat = 6
  · obtain rfl : k = 6#32 := BitVec.eq_of_toNat_eq exit
    have stays : ¬ (6#32).toInt < (6#32).toInt := Int.lt_irrefl _
    cil_loop_finish [stays, current]
    exact (‹Contents m base 8 (carryUpTo limbs 6)›).after_below exitBelow old
  · have lower : k.toNat < 6 := by omega
    have lt : k.toInt < (6#32).toInt := int_lt (by decide) (by simpa using lower)
    have length := carryUpTo_length limbs k.toNat
    obtain ⟨b, hb⟩ : ∃ b, (carryUpTo limbs k.toNat)[k.toNat]? = some b :=
      ⟨_, List.getElem?_eq_getElem (by omega)⟩
    obtain ⟨a, ha⟩ : ∃ a, (carryUpTo limbs k.toNat)[k.toNat + 1]? = some a :=
      ⟨_, List.getElem?_eq_getElem (by omega)⟩
    have baseForm := frame.form valid old
    have succ : (k + 1).toNat = k.toNat + 1 := toNat_succ (count := 6#32) (by simpa using lower)
    have accessNext : access m (base.element 8 (k + 1).toNat) 8 1 true = .ok () := by
      rw [succ]; simpa using room (k.toNat + 1) (by omega)
    have accessThis : access m (base.element 8 k.toNat) 8 1 true = .ok () := by
      simpa using room k.toNat (by omega)
    have nextAddress := add_byte_element frame.wellFormed baseForm (by omega) accessNext
    have thisAddress := add_byte_element frame.wellFormed baseForm (by omega) accessThis
    have loadNext : loadValue m (.address (base.element 8 (k + 1).toNat)) 8 = .ok (.i64 a) := by
      rw [succ]; exact current.load_word ha
    have loadThis := current.load_word hb
    obtain ⟨m1, written1⟩ := write_succeeds
      (bytes := numberBytes (a + b.sshiftRight 62).toNat 8)
      (by simpa [numberBytes_length] using accessNext)
    have shift : BitVec.toNat (62 : BitVec 32) % 64 = 62 := by decide
    have raw : write m (base.element 8 (k + 1).toNat)
        (numberBytes (a + BitVec.sshiftRight b (nat_lit 62)).toNat 8) 1 = .ok m1 := written1
    have member : (base, 8 * 7) ∈ [(base, 8 * 7)] := List.mem_singleton_self _
    have frame1 := frame.write_element raw member (by omega : (k + 1).toNat < 7) old
    have room1 := room.after_write raw
    have current1 := current.write_element raw
    have baseForm1 := frame1.form valid old
    have accessThis1 : access m1 (base.element 8 k.toNat) 8 1 true = .ok () := by
      simpa using room1 k.toNat (by omega)
    have thisAddress1 := add_byte_element frame1.wellFormed baseForm1 (by omega) accessThis1
    have hb1 : ((carryUpTo limbs k.toNat).set (k + 1).toNat (a + BitVec.sshiftRight b (nat_lit 62)))[k.toNat]? = some b := by
      rw [List.getElem?_set_ne (by omega)]; exact hb
    have loadThis1 := current1.load_word hb1
    obtain ⟨m2, written2⟩ := write_succeeds (bytes := numberBytes (b &&& 0x3FFFFFFFFFFFFFFF#64).toNat 8)
      (by simpa [numberBytes_length] using accessThis1)
    have frame2 := frame1.write_element written2 member (by omega : k.toNat < 7) old
    cil_loop_recurse recurse (k + 1) [lt, shift, nextAddress, thisAddress, loadNext, loadThis,
      step_stind_i8_of_write raw, thisAddress1, loadThis1, step_stind_i8_of_write written2]
    all_goals simp only [succ]
    case invariant =>
      refine ⟨by omega, ?_, writable⟩
      have stepped : carryUpTo limbs (k.toNat + 1) =
          ((carryUpTo limbs k.toNat).set (k + 1).toNat (a + BitVec.sshiftRight b 62)).set k.toNat
            (b &&& 0x3FFFFFFFFFFFFFFF#64) := by
        simp only [carryUpTo, carryAt, succ, List.getD_eq_getElem?_getD, ha, hb, Option.getD_some,
          List.getElem?_set_ne (show k.toNat + 1 ≠ k.toNat by omega), mask]
      rw [stepped]
      exact (current1.write_element written2).after_below storedBelow old
    case measure => omega

theorem holds : carryContract.Holds Extracted.program carryIndex := by
  rintro ⟨base, limbs⟩ initial ⟨formed, valid, seven, contents, writable⟩
  obtain ⟨fuel, final, values, ran, rfl, carried, confined⟩ :=
    run initial base limbs formed valid seven contents writable
  exact ⟨fuel, _, ran, confined, (), rfl, carried, carry_spec seven⟩


end Bls12381Proof.Carry
