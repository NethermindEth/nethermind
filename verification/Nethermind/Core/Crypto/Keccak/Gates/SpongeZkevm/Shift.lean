import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.Short

namespace KeccakProof.SpongeZkevm.Gate

/-- The shift `PaddedLastWord` computes from `p` keeps the top `p` bytes and the padding byte. -/
theorem shiftAmount (p : Nat) (small : p < 8) :
    (BitVec.setWidth 32 ((BitVec.ofNat 64 p ^^^ 7#64) <<< 3) &&& 63#32).toNat % 64 = 8 * (7 - p) := by
  have cases : p = 0 ∨ p = 1 ∨ p = 2 ∨ p = 3 ∨ p = 4 ∨ p = 5 ∨ p = 6 ∨ p = 7 := by omega
  rcases cases with rfl | rfl | rfl | rfl | rfl | rfl | rfl | rfl <;> decide

end KeccakProof.SpongeZkevm.Gate
