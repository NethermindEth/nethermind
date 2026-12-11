import Nethermind.Core.Crypto.Keccak.Gates.AbsorbBlocksScalar.Absorb

open KeccakProof.KeccakF1600

namespace KeccakProof.Absorb

/-- `AbsorbBlocksScalar(ref state, ref input, n)` for `0 < n < 2^31` absorbs the `n` 136-byte
    blocks at `input` into the 200-byte state exactly as leanVM's Keccak sponge does
    (`KeccakProof.Sponge.absorbBlocks`: XOR each block's 17 little-endian lanes, then
    `keccakF1600`), without fault and without writing outside the state (`absorbContract`, in
    `AbsorbBlocksScalar/Absorb.lean`). -/
theorem absorb_correctness : absorbContract.Holds Extracted.program 0 := absorbHolds
#print axioms absorb_correctness

end KeccakProof.Absorb
