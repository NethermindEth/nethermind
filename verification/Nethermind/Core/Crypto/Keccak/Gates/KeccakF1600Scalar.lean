import Nethermind.Core.Crypto.Keccak.Gates.KeccakF1600Scalar.Entry

namespace KeccakProof.KeccakF1600

/-- `AbsorbBlocksScalar(ref state, ref null, 0)`, as `KeccakF1600Scalar` calls it, overwrites the
    200-byte state with leanVM's `keccakF1600` of its 25 little-endian lanes, without fault and
    without writing outside the state (`contract`, in `KeccakF1600Scalar/Frame.lean`). -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end KeccakProof.KeccakF1600
