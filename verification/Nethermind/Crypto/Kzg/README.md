# KZG

`Gates/BlsModulusBigEndian.lean` proves that `KzgPolynomialCommitments.BlsModulusBigEndian` reads
back the 32 big-endian bytes of `BLS_MODULUS` (`BlsModulus.lean`). It is part of the point
evaluation proofs in [Nethermind/Evm/Precompiles/CurveInputs](../../Evm/Precompiles/CurveInputs/README.md).

`KzgPolynomialCommitments` is assumed initialized: its static constructor is outside the
extraction. The gate proves its precondition satisfiable (`pre_satisfiable`) on an empty caller
memory.
