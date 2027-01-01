# Nethermind.PQ.Ethereum

The post-quantum signatures of Ethereum's proposals in managed C#, without native dependencies.

The specifications are drafts and still change, so each scheme is pinned to a revision. The code has not been audited.

## Install

```bash
dotnet add package Nethermind.PQ.Ethereum
```

## Schemes

| Scheme | Specification | Public key | Signature | Main types |
|---|---|---:|---:|---|
| leanXMSS | [ethereum/lean-xmss at 3b90ffe](https://github.com/ethereum/lean-xmss/tree/3b90ffe0b12ca3686240cb4024d1c30a3e7bc345) | 40 B | 2,264 B | `LeanXmssPrivateKey`, `LeanXmss` |
| leanSPHINCS, n = 20 | [ethereum/lean-sphincs at d06a1ad](https://github.com/ethereum/lean-sphincs/tree/d06a1ad1e1173ff2a8fcdcfd7233e633ab85423f) | 40 B | 6,772 B | `LeanSphincsN20PrivateKey`, `LeanSphincsN20` |
| leanSig | the [lean consensus specification](https://github.com/leanEthereum/leanSpec), Poseidon1 over KoalaBear | 52 B | 2,536 B | `LeanSig`, `LeanSigParameters` |
| leanVM aggregates, verification only | [leanVM at 5693a0f](https://github.com/leanEthereum/leanVM/tree/5693a0f899bf77f02e59c567e88c8ac22302555a), protocol version 13 | | | `LeanVmAggregate` |

`ProofFrameVerifier` checks the resolved inputs of the [EIP-8141](https://eips.ethereum.org/EIPS/eip-8141) protocol verifiers: leanSPHINCS, and the drafts for SLH-DSA-SHAKE-256 and ML-DSA-44. The execution client resolves zero messages and handles addresses, frame decoding and gas.

The standardized schemes and the hash engines are in [Nethermind.PQ](https://www.nuget.org/packages/Nethermind.PQ).

## Usage

```csharp
using Nethermind.PQ.Ethereum.LeanXmss;

// A key for the 2^10 indices from 0 to 1,023. Generating the full key (b = 32) hashes 2^32 leaves.
using LeanXmssPrivateKey key = LeanXmssPrivateKey.GeneratePruned(b: 10);
byte[] signature = new byte[LeanXmss.SignatureSize];
key.Sign(index: 7, message, signature); // a 40-byte message
bool valid = LeanXmss.Verify(key.PublicKey, message, signature);
```

```csharp
using Nethermind.PQ.Ethereum.LeanSphincs;

using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.Generate(LeanSphincsN20Profile.Standard);
byte[] signature = new byte[LeanSphincsN20.SignatureSize];
key.Sign(message, signature); // a 40-byte message
bool valid = LeanSphincsN20.Verify(key.PublicKey, message, signature);
```

```csharp
using Nethermind.PQ.Ethereum.LeanVm;

LeanVmAggregate.Prepare(); // optional: loads the aggregation program now

// Each claim is a 40-byte public key and the 40-byte message it signed.
bool valid = LeanVmAggregate.Verify(proof, leanXmssClaims, leanSphincsClaims);
```

`LeanXmss`, `LeanSphincsN20` and `LeanSig` also have `VerifyBatch`, which is faster per signature than single calls.

## Limits

- **leanXMSS:** A key must never sign two messages with one index. Persist the next unused index before releasing a signature, and pass it with the original `b` to `FromSeed` to restore the key. Use a new seed for every key, also when only `b` changes. The signer accepts increasing indices only.
- **leanSPHINCS:** The profile is part of the key and changes the public key. Count signing requests, including failed ones, against `LeanSphincsN20.SignatureLimit(profile)`: 130,687 for the standard profile and 33,981,680 for the automated one.
- **leanSig:** A key must never sign two messages in one epoch. The caller has to keep track. `LeanSigSecretKey.FromBytes` checks the shape of a key, not that its parts belong together, so keep a stored key intact. `LeanSigParameters.Test` is for tests and is not secure.
- **leanVM:** Only proofs of protocol version 13 verify. The proof has no version field, so a proof of another version fails like an invalid one.
- **Timing:** Signing is not guaranteed to run in constant time.

## Third-party code

`LeanVm` is a port of the verifier of [leanVM](https://github.com/leanEthereum/leanVM), and `LeanVm/AggregationGuest.bin.br` is its compiled aggregation program. The Poseidon1 constants in `LeanSig` are copied from [leanSpec](https://github.com/leanEthereum/leanSpec), which takes them from [Plonky3](https://github.com/Plonky3/Plonky3). Both projects are used under the MIT License:

Copyright (c) 2026 leanEthereum

Copyright (c) 2025 Ethereum Foundation

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
