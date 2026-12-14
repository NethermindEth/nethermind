import Nethermind.Crypto.Blake2.Gates.ComputeScalar.Entry
import Nethermind.Crypto.Blake2.Gates.ComputeScalar.Witness

namespace Blake2Proof.ComputeScalar

/-- `ComputeScalar(sh, m, rounds)` overwrites `h` in the state with EthLib's
    `Blake2b.compress rounds h m t0 t1 f`, without fault and without writing outside `sh[0..8)`
    (`contract`, in `ComputeScalar/Entry.lean`; `ComputeScalar/Witness.lean` shows its
    precondition is satisfiable). -/
theorem correctness : contract.Holds Extracted.program 0 := holds
#print axioms correctness

end Blake2Proof.ComputeScalar
