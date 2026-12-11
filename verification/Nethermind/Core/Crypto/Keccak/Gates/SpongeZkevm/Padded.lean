import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Subtract

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000

bind_method paddedLastWord paddedLastWordBody :=
  "System.UInt64 Nethermind.Core.Crypto.KeccakHash::PaddedLastWord(System.Byte*,System.UIntPtr)"

/-- `PaddedLastWord(data + length, p)` for `p < 8 ≤ length`, with the end reference formable. -/
def paddedLastWordContract : MethodContract (Reference × Nat × Nat) where
  args x := [.reference (.address { x.1 with offset := x.1.offset + x.2.1 }),
    .scalar (.i64 (BitVec.ofNat 64 x.2.2))]
  pre x m := x.2.2 < 8 ∧ 8 ≤ x.2.1 ∧ ValidCall m [⟨x.1, x.2.1⟩] [] ∧
    form m { x.1 with offset := x.1.offset + x.2.1 } = .ok { x.1 with offset := x.1.offset + x.2.1 }
  footprint _ := []
  post x initial final values := final = initial ∧
    values = [.scalar (.i64 (lastWordOf (ArgumentView.word ⟨x.1, x.2.1⟩ initial (x.2.1 - 8)) x.2.2))]

theorem paddedLastWord_holds : paddedLastWordContract.Holds Extracted.program paddedLastWord := by
  rintro ⟨data, length, p⟩ memory ⟨small, long, valid, endForm⟩
  dsimp only at small long valid endForm ⊢
  have target := valid.input_offset_formed ⟨data, length⟩ (by simp) (length - 8) (by simp; omega)
  simp only at target
  have back := sub_eight endForm (by simp; omega) (by
    simp only [show data.offset + length - 8 = data.offset + (length - 8) by omega]; exact target)
  simp only [show data.offset + length - 8 = data.offset + (length - 8) by omega] at back
  have loaded := valid.input_word_read ⟨data, length⟩ (by simp) (length - 8) (by simp; omega)
  simp only at loaded
  have stepped := step_sub_eight (body := paddedLastWordBody) (pc := 34)
    (args := [.reference (.address { data with offset := data.offset + length }),
      .scalar (.i64 (BitVec.ofNat 64 p))])
    (frame := { activation := memory.nextIdentity, locals := [], owned := [] }) back
  cil_contract_steps [strictAlignment_holds, flagOff, endForm, back, loaded, stepped]
  refine ⟨Confined.refl _ _, _, rfl, rfl, ?_⟩
  rw [shiftAmount p small]
  rfl

end KeccakProof.SpongeZkevm.Gate
