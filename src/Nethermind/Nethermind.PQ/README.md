# Nethermind.PQ

Post-quantum signatures in managed C#, without native dependencies.

The package has the standardized schemes and the hash engines under them. The schemes of Ethereum's post-quantum proposals are in [Nethermind.PQ.Ethereum](https://www.nuget.org/packages/Nethermind.PQ.Ethereum).

The code has not been audited.

## Install

```bash
dotnet add package Nethermind.PQ
```

## Schemes

| Scheme | Specification | Main types |
|---|---|---|
| ML-DSA-44, verification only | FIPS 204, pure, with an optional context | `MlDsa44` |
| SLH-DSA | FIPS 205, all twelve parameter sets, pure and pre-hash; the six sets of draft SP 800-230 | `SlhDsaPrivateKey`, `SlhDsa`, `SlhDsaParameters` |
| XMSS, XMSS^MT | RFC 8391 and SP 800-208, the SHA-256 sets with n = 32 | `XmssPrivateKey`, `XmssVerifier`, `XmssMtPrivateKey`, `XmssMtVerifier` |
| LMS, HSS | RFC 8554 and SP 800-208, the SHA-256 sets with n = 32 and n = 24 | `LmsPrivateKey`, `LmsVerifier`, `HssPrivateKey`, `HssVerifier` |
| Lamport, WOTS, WOTS+, target-sum WOTS, HORS, FORS, Merkle trees | textbook constructions on Keccak-256 | `Nethermind.PQ.Primitives` |

`Nethermind.PQ.Hashing` has the hash engines: `Keccak`, `KeccakF1600`, `Sha256` and `Sha512`. They hash up to eight (Keccak, SHA-512) or sixteen (SHA-256) messages at once with AVX-512 or AVX2. On Arm64, Keccak uses Neon and the SHA3 extension. Every path has a scalar fallback.

## Usage

```csharp
using Nethermind.PQ.SlhDsa;

SlhDsaParameters set = SlhDsaParameters.Sha2_128f;
using SlhDsaPrivateKey key = SlhDsaPrivateKey.Generate(set);
byte[] signature = new byte[set.SignatureSize];
key.Sign(message, context: [], signature);
bool valid = SlhDsa.Verify(set, key.PublicKey, message, context: [], signature);
```

.NET has its own `System.Security.Cryptography.SlhDsa`. A file that imports both namespaces needs an alias for one of them.

```csharp
using Nethermind.PQ.Lms;

using LmsPrivateKey lms = LmsPrivateKey.Generate(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4);
byte[] signature = new byte[lms.SignatureLength];
lms.Sign(message, signature);
byte[] state = lms.ExportState(); // store this before the signature leaves
bool valid = LmsVerifier.Verify(lms.PublicKey, message, signature);
```

Methods that can use several threads take `maxDegreeOfParallelism`. The default is one thread, and zero means all processors. Keys and signatures do not depend on it.

## Limits

- **State:** An XMSS, LMS or HSS key must never sign twice with the same index. The key objects count within a process; the caller has to store the exported state before releasing a signature.
- **Timing:** Signing is not guaranteed to run in constant time.
