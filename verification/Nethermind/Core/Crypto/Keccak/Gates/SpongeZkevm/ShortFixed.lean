import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Short

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- Lane `k` of a message of `length < 136` bytes at `data`: a whole word, or the last partial word
    with its `0x01` padding byte. -/
def shortLane (view : ArgumentView) (memory : Memory) (k : Nat) : W64 :=
  if k < view.width / 8 then ArgumentView.word view memory (8 * k)
  else lastWordOf (ArgumentView.word view memory (view.width - 8)) (view.width % 8)

theorem and_seven (length : Nat) :
    BitVec.ofNat 64 length &&& 7#64 = BitVec.ofNat 64 (length % 8) := by
  apply BitVec.eq_of_toNat_eq
  simp only [BitVec.toNat_and, BitVec.toNat_ofNat]
  rw [show (7 : Nat) % 2 ^ 64 = 2 ^ 3 - 1 from rfl, Nat.and_two_pow_sub_one_eq_mod]
  omega

bind_method shortMessageLane shortMessageLaneBody :=
  "System.UInt64 Nethermind.Core.Crypto.KeccakHash::ShortMessageLane(System.Byte*,System.UIntPtr,System.UIntPtr)"

/-- `ShortMessageLane(data, length, k)` for `8 ≤ length < 136` and `k ≤ length / 8`. -/
def shortMessageLaneContract : MethodContract (Reference × Nat × Nat) where
  args x := [.reference (.address x.1), .scalar (.i64 (BitVec.ofNat 64 x.2.1)),
    .scalar (.i64 (BitVec.ofNat 64 x.2.2))]
  pre x m := 8 ≤ x.2.1 ∧ x.2.1 < 136 ∧ x.2.2 ≤ x.2.1 / 8 ∧ ValidCall m [⟨x.1, x.2.1⟩] [] ∧
    form m { x.1 with offset := x.1.offset + x.2.1 } = .ok { x.1 with offset := x.1.offset + x.2.1 }
  footprint _ := []
  post x initial final values := final = initial ∧
    values = [.scalar (.i64 (shortLane ⟨x.1, x.2.1⟩ initial x.2.2))]

theorem shortMessageLane_holds :
    shortMessageLaneContract.Holds Extracted.program shortMessageLane := by
  rintro ⟨data, length, k⟩ memory ⟨long, short, lane, valid, endForm⟩
  dsimp only at long short lane valid endForm ⊢
  have formed := valid.input_offset_formed ⟨data, length⟩ (by simp) 0 (by simp; omega)
  simp only [Nat.add_zero] at formed
  have shifted : BitVec.ofNat 64 length >>> 3 = BitVec.ofNat 64 (length / 8) := by
    apply BitVec.eq_of_toNat_eq
    simp only [BitVec.toNat_ushiftRight, BitVec.toNat_ofNat]
    rw [Nat.mod_eq_of_lt (by omega), Nat.mod_eq_of_lt (by omega), Nat.shiftRight_eq_div_pow]
  have masked := and_seven length
  have added : add memory data 1 (BitVec.ofInt 64 (BitVec.ofNat 64 length).toInt) =
      .ok { data with offset := data.offset + length } := by
    rw [BitVec.ofInt_toInt]
    exact add_word formed endForm (by simp only [BitVec.toNat_ofNat]; omega)
  by_cases whole : k < length / 8
  · have below : BitVec.ofNat 64 k < BitVec.ofNat 64 (length / 8) := by
      rw [BitVec.lt_def]; simp only [BitVec.toNat_ofNat]
      rw [Nat.mod_eq_of_lt (by omega), Nat.mod_eq_of_lt (by omega)]; exact whole
    cil_contract_steps [readLane_holds, readLaneContract, valid, shifted, below, formed]
    exact ⟨Confined.refl _ _, _, rfl, rfl, by simp [shortLane, whole]⟩
  · have notBelow : ¬ BitVec.ofNat 64 k < BitVec.ofNat 64 (length / 8) := by
      rw [BitVec.lt_def]; simp only [BitVec.toNat_ofNat]
      rw [Nat.mod_eq_of_lt (by omega), Nat.mod_eq_of_lt (by omega)]; exact whole
    cil_contract_steps [paddedLastWord_holds, paddedLastWordContract, valid, shifted, notBelow,
      masked, added, endForm, formed]
    exact ⟨Confined.refl _ _, _, rfl, rfl, by simp [shortLane, whole]⟩

/-- Reads of `view` that held before a write apart from it still hold after it. -/
theorem bytes_after_write_apart {m after : Memory} {view : ArgumentView} {r : Reference}
    {bytes : List (BitVec 8)} {alignment : Nat}
    (loaded : read m view.reference view.width 1 = .ok (view.bytes m))
    (written : write m r bytes alignment = .ok after)
    (apart : Apart view.reference view.width (r, bytes.length)) :
    view.bytes after = view.bytes m :=
  (read_result_snapshot (write_preserves_disjoint_read written loaded apart)).symm

bind_method absorbShortFixed absorbShortFixedBody :=
  "System.Void Nethermind.Core.Crypto.KeccakHash::AbsorbShortFixed(System.UInt64&,System.Byte*,System.UIntPtr)"

/-- The 25 lanes `AbsorbShortFixed` leaves: the message's lanes up to the padded one, then zeros. -/
def shortState (view : ArgumentView) (memory : Memory) : List W64 :=
  (List.range 25).map fun j => if j ≤ view.width / 8 then shortLane view memory j else 0

/-- Input: state, data, length. `AbsorbShortFixed` for the lengths `Sponge` dispatches to it. -/
def absorbShortFixedContract : MethodContract (Reference × Reference × Nat) where
  args x := [.reference (.address x.1), .reference (.address x.2.1),
    .scalar (.i64 (BitVec.ofNat 64 x.2.2))]
  pre x m := (x.2.2 = 20 ∨ x.2.2 = 32 ∨ x.2.2 = 64) ∧ ValidCall m [⟨x.2.1, x.2.2⟩] [⟨x.1, 200⟩] ∧
    (∀ entry ∈ [(x.1, 200)], Apart x.2.1 x.2.2 entry) ∧
    form m { x.2.1 with offset := x.2.1.offset + x.2.2 } =
      .ok { x.2.1 with offset := x.2.1.offset + x.2.2 }
  footprint x := [(x.1, 200)]
  post x initial final values := values = [] ∧
    ValidCall final [⟨x.2.1, x.2.2⟩] [⟨x.1, 200⟩] ∧
    Contents final x.1 8 (shortState ⟨x.2.1, x.2.2⟩ initial)

theorem absorbShortFixed_holds :
    absorbShortFixedContract.Holds Extracted.program absorbShortFixed := by
  rintro ⟨state, data, length⟩ memory ⟨fixed, valid, apart, endForm⟩
  dsimp only at fixed valid apart endForm ⊢
  rcases fixed with rfl | rfl | rfl
  all_goals
    cil_contract_steps [zeroState_holds, zeroStateContract, valid]
    obtain ⟨-, validState, zeroed⟩ := call.post
    have validZero := valid.after_confined call.framed validState.wellFormed
      fun input member => by
        simp only [List.mem_singleton] at member
        subst member
        exact apart
    have loadedZero := call.framed.read_apart valid.wellFormed
      (valid.input_snapshot _ (List.mem_singleton_self _)) apart
    cil_contract_steps [shortMessageLane_holds, shortMessageLaneContract, validZero, endForm]
    done

end KeccakProof.SpongeZkevm.Gate
