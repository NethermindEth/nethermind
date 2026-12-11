import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.ShortFixed

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000

/-- Reads of `view` that held before a write apart from it still hold after it. -/
theorem bytes_after_write_apart {m after : Memory} {view : ArgumentView} {r : Reference}
    {bytes : List (BitVec 8)} {alignment : Nat}
    (loaded : read m view.reference view.width 1 = .ok (view.bytes m))
    (written : write m r bytes alignment = .ok after)
    (apart : Apart view.reference view.width (r, bytes.length)) :
    view.bytes after = view.bytes m :=
  (read_result_snapshot (write_preserves_disjoint_read written loaded apart)).symm

/-- A store of lane `k` of a message, read from memory the message's bytes are unchanged in,
    sets that lane to the message's lane in the original memory. -/
theorem write_lane {m after orig : Memory} {state : Reference} {xs : List W64} {k : Nat}
    {v : ArgumentView} (contents : Contents m state 8 xs)
    (loaded : read m v.reference v.width 1 = .ok (v.bytes orig))
    (written : write m (state.element 8 k) (numberBytes (shortLane v m k).toNat 8) 1 = .ok after) :
    Contents after state 8 (xs.set k (shortLane v orig k)) := by
  have same : v.bytes m = v.bytes orig := (read_result_snapshot loaded).symm
  have lane : shortLane v m k = shortLane v orig k := by
    simp only [shortLane, ArgumentView.word_eq, same]
  rw [← lane]
  exact contents.write_element written

/-- A lane store into the state is apart from a message apart from the state. -/
theorem lane_apart {data state r : Reference} {length : Nat} {bytes : List (BitVec 8)} (o : Nat)
    (apart : Apart data length (state, 200)) (same : r.allocation = state.allocation)
    (place : r.offset = state.offset + o) (len : bytes.length = 8) (within : o + 8 ≤ 200) :
    data.allocation ≠ r.allocation ∨ data.offset + length ≤ r.offset ∨
      r.offset + bytes.length ≤ data.offset := by
  rw [same, place, len]
  rcases apart with h | h | h
  · exact Or.inl h
  · exact Or.inr (Or.inl (by simp only at h; omega))
  · exact Or.inr (Or.inr (by simp only at h; omega))

set_option hygiene false in
/-- Carries the state run, the lanes, the message read, the call validity and the message end
    across the store `w` of lane `k`, wherever that store is in the context. -/
local macro "store_lane " w:ident k:num : tactic => `(tactic| (
  try have framedZero := confined_state_write framedZero $w rfl (by first | omega | (simp only [numberBytes_length] <;> omega)) (by first | omega | (simp only [numberBytes_length] <;> omega))
  try have zeroed := write_lane (k := $k) (v := ⟨data, _⟩) zeroed loadedZero $w
  try have loadedZero := write_preserves_disjoint_read $w loadedZero (lane_apart (8 * $k) (apart _ (List.mem_singleton_self _)) rfl rfl (by simp [numberBytes_length]) (by decide))
  try have validZero := validZero.after_write $w
  try have endCalled := write_preserves_form $w endCalled))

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

set_option maxHeartbeats 4000000 in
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
    have framedZero : Confined [(state, 200)] memory called := call.framed
    have endCalled := call.framed.form valid.wellFormed endForm
    cil_contract_steps [shortMessageLane_holds, shortMessageLaneContract, validZero, endForm]
    all_goals
      store_lane written 0
      store_lane written_1 1
      store_lane written_2 2
      store_lane written_3 3
      store_lane written_4 4
      store_lane written_5 5
      store_lane written_6 6
      store_lane written_7 7
      store_lane written_8 8
    · refine ⟨framedZero, _, rfl, rfl, validZero, ?_⟩
      refine Eq.mp (congrArg (Contents _ _ 8) ?_) zeroed
      apply List.ext_getElem (by simp [shortState])
      intro i _ _
      simp only [shortState, List.getElem_map, List.getElem_range, List.getElem_set,
        List.getElem_replicate]
      repeat' split
      all_goals first | rfl | omega | (subst_vars; rfl)
    all_goals
      dsimp only [shortMessageLaneContract]
      exact ⟨by decide, by decide, by decide,
        validZero.mono (fun _ member => member) (fun _ member => nomatch member), endCalled⟩

end KeccakProof.SpongeZkevm.Gate
