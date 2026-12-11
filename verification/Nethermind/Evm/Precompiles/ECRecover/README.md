# ECRecover

Proofs about `Nethermind.Evm.Precompiles.ECRecoverPrecompile` (address `0x01`) against EthLib's
`EthLib.Execution.Evm.Precompiles.Ecrecover`.

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `GetRecoveryId-scalar` | `Signature::GetRecoveryId(ulong)` | `ECRecoverProof.GetRecoveryId.correctness` |

`Signature.GetRecoveryId` (Nethermind.Core) returns `getRecoveryId v` (`RecoveryId.lean`) from any
well-formed memory, without fault and without changing caller memory. `getRecoveryId_toNat`: on a
`v` of 27 or 28 that is `v - 27`. Axioms: `propext`, `Classical.choice`, `Quot.sound`.

LeanCIL cannot extract the precompile's own methods yet (see "Not covered"), so `Model.lean`
transcribes `Run`, `RunInternal(ReadOnlyMemory<byte>)` and `RunInternal(ReadOnlySpan<byte>)` into
Lean, line by line, with the secp256k1 recovery and the Keccak-256 hash as parameters, and proves:

- `run_eq_compute`: for every input, the transcription is EthLib's `compute`, given that the
  natives meet their contracts (`RecoverMeets`, `HashMeets`). So:
  - the first 128 bytes are read, a shorter input right-padded with zeros, a longer one cut;
  - the output is empty unless the top 31 bytes of the `v` word are zero and `v` is 27 or 28;
  - an `r` or `s` outside `[1, n)`, or a failed recovery, gives the empty output: the result is
    never an error;
  - otherwise the output is the 20-byte address left-padded with 12 zero bytes to 32.
- `run_normalize`: `run` on `NormalizeInput` of an input, the key of the precompile result cache,
  is `run` on the input, so the cache cannot give one input the result of another.
- `ecrecover_eq_run`: EthLib's `ecrecover` fails out of gas exactly below `ecrecoverGas` (3000,
  `GAS_ECRECOVER`) and otherwise returns `run`. Nethermind charges `BaseGasCost` = 3000 and
  `DataGasCost` = 0 at every fork; `Vectors.cs` checks both on the compiled precompile.

Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## Assumed contracts

| Native | Called through | Contract |
| --- | --- | --- |
| secp256k1 public-key recovery (libsecp256k1 `secp256k1_ecdsa_recover`, or the zkEVM accelerator) | `EthereumEcdsa.RecoverAddressRaw` → `SecP256k1.RecoverKeyFromCompact` | `RecoverMeets`: for a recovery id of 0 or 1, the 64-byte key EthLib's `Ecdsa.recover` gives, or failure when it fails; this includes rejecting an `r` or `s` outside `[1, n)`, which the managed code does not check |
| Keccak-256 | `KeccakCache.ComputeTo` | `HashMeets`: EthLib's `keccak256` |

Both are satisfiable: `specRecover_meets` and `keccak_meets` give witnesses.

The Keccak target (`Nethermind/Core/Crypto/Keccak`) proves the scalar permutation inside this
hash; the sponge around it and `KeccakCache.ComputeTo` are not yet proved, so `HashMeets` stays an
assumption.

## Transcription

| C# | Lean |
| --- | --- |
| `Run(input, spec)`; its per-thread cache returns an earlier result for the same 128 bytes, so it is not part of the function, given that no caller writes to the returned array | `run` |
| `RunInternal(ReadOnlyMemory<byte>)`: copies a short input into 128 zeroed bytes | `bytesAt` |
| `RunInternal(ReadOnlySpan<byte>)` | `runWords` |
| `publicKey[(RecoveredPublicKeyLength - PublicKeyLength)..]`, with `RecoveredPublicKeyLength` 65 in `ECRecoverPrecompile.std.cs` (`0x04 ‖ x ‖ y`) and 64 in `ECRecoverPrecompile.zkevm.cs` (`x ‖ y`) | folded into `Recovery`, which returns the 64 bytes `x ‖ y`: correct only if each build's native writes the key in that layout |
| `NormalizeInput`, the key of the precompile result cache | `normalize`; `run_normalize`: `run` on the key is `run` on the input |
| `InputLength`, `BaseGasCost` | `inputLength`, `ecrecoverGas` |
| `Signature.GetRecoveryId` | `getRecoveryId`, gated |

The transcription is bound to the C# by reading and by `Vectors.cs`, which CI does not run: a later
change to `ECRecoverPrecompile` leaves the proofs green until the precompile is extracted or
`Vectors.cs` is rerun.

## Vectors

`Vectors.py` runs EELS's osaka `ecrecover` (execution-specs
`16898000911c1e3caa57be08509536c10ae92d3e`) on the 52 cases of
`tests/frontier/precompiles/test_ecrecover.py` and 69 edge inputs (input lengths 0 to 256, bad `v`
words, `r` and `s` at 0, `n`, `n + 1`, `p` and the maximum, random signatures), and writes
`Vectors.txt` and `Vectors.lean`:

```bash
python Vectors.py <execution-specs checkout>              # needs spec256k1
python Vectors.py <execution-specs checkout> --nethermind # also runs Vectors.cs
```

`Vectors.lean` checks EthLib's `compute` and `run` against 78 of them with `#guard`, and three
negative controls that must fail. `Vectors.cs` runs all 121 through the compiled precompile twice
(the second run hits its cache), then on their `NormalizeInput` keys, and checks the gas; changing
one expected output fails it.

## Not covered

`leancil blockers` admits only `Signature::GetRecoveryId(UInt64)`. The rest:

| Method | Blockers |
| --- | --- |
| `BaseGasCost`, `DataGasCost` | the `IReleaseSpec` parameter; `DataGasCost` also `ReadOnlyMemory<byte>` |
| `Run` | the `ThreadStatic` cache fields (`ldsfld`/`stsfld`), `MemoryExtensions.SequenceEqual`, and everything below |
| `RunInternal(ReadOnlyMemory<byte>)` | `ReadOnlyMemory<byte>` and its `Span` and `Length` getters |
| `RunInternal(ReadOnlySpan<byte>)` | the types `Result<byte[]>` and `ValueHash256`; calls to `Result<byte[]>.op_Implicit`, `Bytes.AreEqual`, `EthereumEcdsa.RecoverAddressRaw`, `KeccakCache.ComputeTo` |
| `Bytes.AreEqual` | `SequenceEqual`, the `Bytes` static constructor |
| `KeccakCache.ComputeTo` | the `KeccakState` inline array, static constructors, `Interlocked` and `Volatile` |
| `EthereumEcdsa.RecoverAddressRaw` | calls `SecP256k1.RecoverKeyFromCompact` in another assembly, so it cannot be an assumed contract |
