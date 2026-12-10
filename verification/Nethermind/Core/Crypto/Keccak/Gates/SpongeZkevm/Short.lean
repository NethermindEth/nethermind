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
    add m r 1 (0xFFFFFFFFFFFFFFF8#64) = .ok { r with offset := r.offset - 8 } := by
  have fits := form_offset_lt formed
  have sum : (BitVec.ofNat 64 r.offset + BitVec.ofNat 64 1 * 0xFFFFFFFFFFFFFFF8#64).toNat =
      r.offset - 8 := by
    simp only [BitVec.toNat_add, BitVec.toNat_mul, BitVec.toNat_ofNat]
    omega
  simp only [add, formed, sum, Bind.bind, Except.bind]
  exact target

set_option maxHeartbeats 1000000 in
/-- Subtracting the int32 byte offset `8` from a pointer moves it back by eight bytes. -/
theorem step_sub_eight {body : CIL.Method} {pc : Nat} {args : List Value} {frame : Frame}
    {memory : Memory} {r r' : Reference}
    (back : add memory r 1 (0xFFFFFFFFFFFFFFF8#64) = .ok r') (rest : List Value) :
    step body CIL.Instruction.sub pc args frame
        (Value.scalar (CIL.Value.i32 (8 : W32)) :: Value.reference (ManagedReference.address r) :: rest)
        memory =
      .ok (FrameAction.next (pc + 1) (Value.reference (ManagedReference.address r') :: rest) frame
        memory) := by
  have shift : BitVec.ofInt 64 (-(8 : W32).toInt) = 0xFFFFFFFFFFFFFFF8#64 := by decide
  have clean : (CIL.Value.i32 (8 : W32)).hasUnspecified = false := rfl
  simp only [step, referenceSubtractCall, referenceSubtract, displaceReference, CIL.offsetValue,
    referenceAt, checkedAt, shift, observerCount, unspecifiedOperands, List.take, List.any,
    Value.hasUnspecified, Bool.or_false, clean, Bool.false_eq_true, ite_false, bind_assoc,
    pure_bind]
  simp only [Bind.bind, Except.bind, back, Except.mapError, Pure.pure, Except.pure]

/-- The shift `PaddedLastWord` computes from `p` keeps the top `p` bytes and the padding byte. -/
theorem shiftAmount (p : Nat) (small : p < 8) :
    (BitVec.setWidth 32 ((BitVec.ofNat 64 p ^^^ 7#64) <<< 3) &&& 63#32).toNat % 64 = 8 * (7 - p) := by
  match p, small with
  | 0, _ => decide | 1, _ => decide | 2, _ => decide | 3, _ => decide
  | 4, _ => decide | 5, _ => decide | 6, _ => decide | 7, _ => decide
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
  refine ⟨Confined.refl _ _, _, rfl, rfl, ?_⟩
  rw [shiftAmount p small]
  rfl

end KeccakProof.SpongeZkevm.Gate
