import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Zero

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000
set_option pp.deepTerms true
set_option pp.maxSteps 100000000
set_option pp.proofs true

/-- Byte-pointer arithmetic `r - 8` lands `8` bytes back when both ends are formed. -/
theorem sub_eight {m : Memory} {r : Reference}
    (formed : form m r = .ok r) (back : 8 ≤ r.offset)
    (target : form m { r with offset := r.offset - 8 } = .ok { r with offset := r.offset - 8 }) :
    add m r 1 (BitVec.ofInt 64 (-8)) = .ok { r with offset := r.offset - 8 } := by
  have fits := form_offset_lt formed
  have sum : (BitVec.ofNat 64 r.offset + BitVec.ofNat 64 1 * BitVec.ofInt 64 (-8)).toNat =
      r.offset - 8 := by
    rw [show BitVec.ofInt 64 (-8) = BitVec.ofNat 64 (2 ^ 64 - 8) from rfl]
    simp only [BitVec.toNat_add, BitVec.toNat_mul, BitVec.toNat_ofNat]
    omega
  simp only [add, formed, sum, Bind.bind, Except.bind]
  exact target

set_option maxHeartbeats 1000000 in
/-- Subtracting an int32 byte offset from a pointer moves it back by that offset. -/
theorem step_sub_eight {body : CIL.Method} {pc : Nat} {args : List Value} {frame : Frame}
    {memory : Memory} {r r' : Reference}
    (back : add memory r 1 (BitVec.ofInt 64 (-8)) = .ok r') :
    ∀ rest : List Value, step body .sub pc args frame
      (.scalar (.i32 8#32) :: .reference (.address r) :: rest) memory =
      .ok (.next (pc + 1) (.reference (.address r') :: rest) frame memory := by
  intro rest
  have shift : BitVec.ofInt 64 (-(8#32).toInt) = BitVec.ofInt 64 (-8) := rfl
  simp only [step, referenceSubtractCall, referenceSubtract, displaceReference, CIL.offsetValue,
    referenceAt, checkedAt, shift, back]
  rfl

/-- The value `PaddedLastWord` returns from the word `w` that ends at the input's end: its top
    `p` bytes, then the `0x01` padding byte. -/
def lastWordOf (w : W64) (p : Nat) : W64 :=
  ((w >>> 8) ||| 0x0100000000000000#64) >>> (8 * (7 - p))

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
  done

end KeccakProof.SpongeZkevm.Gate
