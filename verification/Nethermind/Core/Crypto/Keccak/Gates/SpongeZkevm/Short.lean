import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Zero

open CIL.Safety
open CIL (W32 W64)

namespace KeccakProof.SpongeZkevm.Gate

set_option maxRecDepth 100000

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
  have dispatch : step body CIL.Instruction.sub pc args frame
        (Value.scalar (CIL.Value.i32 (8 : W32)) :: Value.reference (ManagedReference.address r) :: rest)
        memory =
      (do
        let result ← displaceReference memory (.address r) 1 (-(8 : W32).toInt)
        return FrameAction.next (pc + 1) (Value.reference result :: rest) frame memory) := rfl
  rw [dispatch, displaceReference, referenceAt_address, shift]
  simp only [checkedAt, back, Bind.bind, Except.bind, Except.mapError, Pure.pure, Except.pure]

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

end KeccakProof.SpongeZkevm.Gate
