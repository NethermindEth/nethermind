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
    have unit : BitVec.ofNat 64 1 * 0xFFFFFFFFFFFFFFF8#64 = 0xFFFFFFFFFFFFFFF8#64 := by decide
    have low : r.offset - 8 < 2 ^ 64 := by omega
    rw [unit, BitVec.toNat_add, show (0xFFFFFFFFFFFFFFF8#64).toNat = 2 ^ 64 - 8 from rfl,
      BitVec.toNat_ofNat, Nat.mod_eq_of_lt fits,
      show r.offset + (2 ^ 64 - 8) = r.offset - 8 + 2 ^ 64 by omega, Nat.add_mod_right,
      Nat.mod_eq_of_lt low]
  simp only [add, formed, sum, Bind.bind, Except.bind]
  exact target

/-- The value `PaddedLastWord` returns from the word `w` that ends at the input's end: its top
    `p` bytes, then the `0x01` padding byte. -/
def lastWordOf (w : W64) (p : Nat) : W64 :=
  ((w >>> 8) ||| 0x0100000000000000#64) >>> (8 * (7 - p))

end KeccakProof.SpongeZkevm.Gate
