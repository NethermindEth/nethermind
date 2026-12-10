import Nethermind.Core.Crypto.Keccak.Gates.SpongeZkevm.ShortFixed

/-! The `KeccakHash.Sponge` gate on the zkEVM guest. Work in progress: the gate theorem is
    `AbsorbShortFixed`'s contract until `Sponge`'s own contract is proved. -/

namespace KeccakProof.SpongeZkevm.Gate

theorem sponge_fixed_holds :
    absorbShortFixedContract.Holds Extracted.program absorbShortFixed :=
  absorbShortFixed_holds

#print axioms sponge_fixed_holds

end KeccakProof.SpongeZkevm.Gate
