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
