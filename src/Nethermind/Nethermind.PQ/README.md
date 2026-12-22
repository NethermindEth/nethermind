# nethermind-pq

Efficient, pure C# signature algorithms for .NET 10 and .NET 11, without native runtime dependencies: the schemes of Ethereum's post-quantum proposals (leanXMSS, leanSPHINCS, leanSig), the standards (ML-DSA-44 verification of FIPS 204, SLH-DSA of FIPS 205, XMSS of RFC 8391, LMS and HSS of RFC 8554) and the one-time and few-time schemes they are built from. It also verifies leanVM aggregate proofs (leanSTARK) of leanXMSS and leanSPHINCS signatures; EIP-8288 puts aggregates of leanSPHINCS signatures alone in blocks.

A hash-based signature spends nearly all of its time on very many short hashes that do not depend on one another. The code is built around that: Keccak-f[1600] on eight states at once, SHA-256 on sixteen, SHA-512 on eight and Poseidon1 on sixteen, in AVX-512 registers (AVX2 and plain code as fallbacks; on Arm64, Keccak-f[1600] in Neon registers, with the SHA3 extension on .NET 11), and every scheme written so that its hashes arrive in full batches. On one thread it generates SLH-DSA keys and signs two to four times faster than the SPHINCS+ reference implementation in C with AVX2 and about ten times faster than OpenSSL 3.5, with the same keys and signatures. For the hash-based schemes in the comparison it is faster than the fastest C or Rust implementation that could be built on the test machine; see [benchmarks](#benchmarks).

Development status: implemented and checked against published test vectors, other implementations and second implementations written from the specifications; see [what is checked against what](docs/design.md#checking). leanXMSS matches Ethereum's reference signer and registration proofs. For the November 32-byte-key draft, leanSPHINCS reproduces the published EthLib and Rust keys and signatures byte for byte. See [signature formats covered by the tests](docs/design.md#signature-formats). Not audited. Signing time varies with randomizer searches; see [limits](#limits). leanXMSS, leanSPHINCS and leanSig follow drafts that are still changing.

## Packages and schemes

The repository builds two packages:

- **`Nethermind.PQ`**: the standards (ML-DSA-44 verification, SLH-DSA, XMSS, LMS and HSS), the one-time and few-time schemes under them, and the hash engines. It has no dependency.
- **`Nethermind.PQ.Ethereum`**: the schemes of Ethereum's post-quantum proposals (leanXMSS, leanSPHINCS, leanSig) and the verifier of leanVM aggregate proofs. It depends on `Nethermind.PQ` and uses only what is public there.

| Scheme | Specification | Public key | Signature | Namespace |
|---|---|---:|---:|---|
| ML-DSA-44 (verification only) | [FIPS 204](https://doi.org/10.6028/NIST.FIPS.204), pure interface with an optional context | 1,312 B | 2,420 B | `Nethermind.PQ.MlDsa` |
| SLH-DSA | FIPS 205: all twelve parameter sets, pure and pre-hash; the six sets of draft SP 800-230, marked as drafts | 32 to 64 B | 7,856 to 49,856 B | `Nethermind.PQ.SlhDsa` |
| XMSS, XMSS^MT | RFC 8391, SP 800-208: the SHA-256 sets with n = 32 | 68 B | 2,500 B and up | `Nethermind.PQ.Xmss` |
| LMS, HSS | RFC 8554, SP 800-208: the SHA-256 sets with n = 32 and n = 24 | 56 B (LMS) | 1,292 B and up | `Nethermind.PQ.Lms` |
| Lamport, WOTS, WOTS+, target-sum WOTS, HORS, FORS, Merkle tree | the textbook constructions, on one tweakable hash (Keccak-256) | | | `Nethermind.PQ.Primitives` |
| leanXMSS | [ethereum/lean-xmss](https://github.com/ethereum/lean-xmss/tree/3b90ffe0b12ca3686240cb4024d1c30a3e7bc345): Keccak-256, one height-32 tree, WOTS+C | 40 B | 2,264 B | `Nethermind.PQ.Ethereum.LeanXmss` |
| leanSPHINCS | draft of November 2026: Keccak-256, stateless, 2^30 signatures | 32 B | 7,740 B | `Nethermind.PQ.Ethereum.LeanSphincs` |
| leanSPHINCS (n = 20) | [ethereum/lean-sphincs](https://github.com/ethereum/lean-sphincs) at d06a1ad: Keccak-256 and SHAKE256, stateless, 130,687 or 33,981,680 signing requests per key (two profiles) | 40 B | 6,772 B | `Nethermind.PQ.Ethereum.LeanSphincs` (`LeanSphincsN20`) |
| leanSig | lean consensus specification: Poseidon1 over KoalaBear, generalised XMSS, lifetime 2^32 | 52 B | 2,536 B | `Nethermind.PQ.Ethereum.LeanSig` |
| leanVM aggregate (verification only) | leanVM at commit 17cb5cc6, protocol version 1: a STARK over GF(2^128) with WHIR, that leanXMSS and leanSPHINCS claims had valid signatures | | 160 and 188 kB at log inverse rate 2, 123 to 222 kB across rates 1 to 4 | `Nethermind.PQ.Ethereum.LeanVm` |

The hash engines are public as well (`Nethermind.PQ.Hashing`): `Keccak`, `KeccakF1600`, `Sha256`, `Sha512`.

## Usage

Use `MlDsa44.Verify(publicKey, message, context, signature)` with the encoded public key, the original message and a context of up to 255 bytes. Pass `[]` for the empty context. Verification uses the managed SHAKE engines and requires no operating system ML-DSA provider.

```csharp
using Nethermind.PQ.Ethereum.LeanXmss;

byte[] message = new byte[32]; // replace with the digest to sign

// A pruned key for 1,024 indices. Zero threads means all processors.
using LeanXmssPrivateKey key = LeanXmssPrivateKey.GeneratePruned(b: 10, maxDegreeOfParallelism: 0);
byte[] xmssMessage = new byte[LeanXmss.MessageSize];
message.CopyTo(xmssMessage, 0); // EIP-8483 uses a 32-byte registration digest followed by eight zeros.
byte[] signature = new byte[LeanXmss.SignatureSize];
key.Sign(index: 7, xmssMessage, signature);
bool valid = LeanXmss.Verify(key.PublicKey, xmssMessage, signature);

// For a batch, concatenate one key and one signature per result.
bool[] results = new bool[count];
LeanXmss.VerifyBatch(publicKeys, xmssMessage, signatures, results);
```

Choose `b` from 0 to 32. The key can sign at indices 0 through 2^b − 1. Generating the full tree (`b = 32`) hashes all 2^32 leaves.
Use a fresh, independent random seed for each new key, including when increasing `b`.
Never sign two messages with one index. Persist the next unused index before releasing a signature.
Save the original `b` from `key.IndexBits` and restore with `FromSeed(b, seed, firstUnusedIndex)`.

This signer supports increasing leaf indices, including a single [EIP-8483](https://eips.ethereum.org/EIPS/eip-8483)
registration proof. It cannot sign out of order as in [EIP-8530](https://eips.ethereum.org/EIPS/eip-8530)
or exchange [EIP-8559](https://eips.ethereum.org/EIPS/eip-8559) used leaf ranges.
See [encoding and pruning](docs/design.md#leanxmss) and [leanXMSS timings](docs/performance.md#leanxmss).

The LMS and XMSS keys count their signatures themselves; `ExportState` gives what has to be stored.

```csharp
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.PQ.SlhDsa;

// leanSPHINCS: stateless, nothing to remember between signatures.
using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.Generate();
byte[] signature = new byte[LeanSphincs.SignatureSize];         // 7,740 bytes
key.Sign(message, signature);
bool valid = LeanSphincs.Verify(key.PublicKey, message, signature);

// leanSPHINCS of ethereum/lean-sphincs: 40-byte messages; the profile is part of the key.
using LeanSphincsN20PrivateKey key20 = LeanSphincsN20PrivateKey.Generate(LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
byte[] message20 = new byte[LeanSphincsN20.MessageSize];
byte[] signature20 = new byte[LeanSphincsN20.SignatureSize];    // 6,772 bytes
key20.Sign(message20, signature20);
bool valid20 = LeanSphincsN20.Verify(key20.PublicKey, message20, signature20);

// SLH-DSA of FIPS 205: any of the twelve sets, any message length, an optional context.
SlhDsaParameters set = SlhDsaParameters.Sha2_128f;
using SlhDsaPrivateKey slhDsa = SlhDsaPrivateKey.Generate(set);
byte[] signature2 = new byte[set.SignatureSize];
slhDsa.Sign(message, context: [], signature2);
bool valid2 = SlhDsa.Verify(set, slhDsa.PublicKey, message, context: [], signature2);
```

```csharp
using Nethermind.PQ.Ethereum.LeanVm;

// A leanVM aggregate: one proof for many claims, each a 32-byte public key then the 32-byte message it signed.
LeanVmAggregate.Prepare();                                      // optional: loads the aggregation program now
bool valid = LeanVmAggregate.Verify(proof, leanXmssClaims, leanSphincsClaims);
```

EIP-8288 admits only leanSPHINCS signatures, so its callers pass an empty leanXMSS list; aggregates that mix the two schemes are leanVM's general case. The verifier is pinned to leanVM commit `17cb5cc6bb9af2321cfff3a50ccbeaf612e0113b` (protocol version 1), the commit of the `Ethereum.LeanPq` 0.19.2 bindings that Nethermind's native backend uses; the tests compare every verdict with theirs. Claims may come in any order and repeat. A proof of another protocol version, or with a LeanDA blob commitment, does not verify.

.NET 10 has a type `System.Security.Cryptography.SlhDsa`; a file that imports both namespaces needs an alias for one of them.

```csharp
using Nethermind.PQ.Ethereum.LeanSig;

// leanSig: the signature of the lean consensus specification, on Poseidon1 over KoalaBear.
LeanSigParameters parameters = LeanSigParameters.Prod;
(LeanSigPublicKey publicKey, LeanSigSecretKey secretKey) =
    LeanSig.GenerateKey(parameters, activationEpoch: 0, activeEpochs: 1 << 17, maxDegreeOfParallelism: 0);
LeanSigSignature signature = LeanSig.Sign(secretKey, epoch: 5, message);
bool valid = LeanSig.Verify(publicKey, epoch: 5, message, signature);
byte[] wire = signature.ToBytes();                              // 2,536 bytes, the SSZ encoding
```

```csharp
using Nethermind.PQ.Lms;
using Nethermind.PQ.Xmss;

using LmsPrivateKey lms = LmsPrivateKey.Generate(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4);
byte[] signature = new byte[lms.SignatureLength];
lms.Sign(message, signature);
bool valid = LmsVerifier.Verify(lms.PublicKey, message, signature);
byte[] state = lms.ExportState();                               // store this before the signature leaves

using XmssPrivateKey xmss = XmssPrivateKey.Generate(XmssParameters.Sha2_10_256, maxDegreeOfParallelism: 0);
```

Every operation that can use several threads takes `maxDegreeOfParallelism`: a positive number is that many threads, zero or less is all processors, the default is one. Keys and signatures never depend on it. These examples are compiled and run by the tests (`ReadmeTests.cs`).

### Ethereum proof frames

`Nethermind.PQ.Ethereum.ProofFrameVerifier` checks the resolved key, message and proof from the draft [SLH-DSA](https://github.com/ethereum/EIPs/pull/12945) and [ML-DSA-44](https://github.com/ethereum/EIPs/pull/12902) verifiers. Each takes the 32-byte Keccak-256 commitment to the encoded public key, the 32-byte message and the proof including the public key. The execution client resolves zero messages and handles addresses, frame decoding and gas.

- `VerifySlhDsaShake256s` and `VerifySlhDsaShake256f` check pure signatures with the empty context. The tests use the [proposal vectors](https://github.com/ethereum/EIPs/blob/ea99442667b658338af46ef95037f893c0723430/assets/eip-8562/verifier-vectors.json).
- `VerifyMlDsa44` checks a direct signature. `VerifyMlDsa44WebAuthn` checks the assertion type, challenge, user presence and signed authenticator and client data. Applications remain responsible for origin and relying-party policy.

## Build and test

Use the .NET 11 SDK in [global.json](global.json). Both packages target `net10.0;net11.0`. The single console test runner defaults to net11.0; use `dotnet run`, not `dotnet test`.

```powershell
dotnet build Nethermind.PQ.slnx -c Release
dotnet run --project tests/Nethermind.PQ.Tests -c Release
dotnet run --project tests/Nethermind.PQ.Tests -c Release -- --quick --filter 'LeanXmss|SlhDsa'
dotnet run --project tests/Nethermind.PQ.Tests -c Release -p:NethermindPQTestTargetFramework=net10.0
dotnet pack Nethermind.PQ.slnx -c Release -o artifacts/packages
```

`--filter` selects test groups by name; `--quick` shortens the long ones. To run the code paths of other machines on a machine with AVX-512, set `DOTNET_EnableAVX512=0` (the AVX2 paths) or `DOTNET_EnableAVX2=0` (no vectors) before the run, and on Arm64 `DOTNET_EnableArm64Sha3=0` (Neon without SHA3) or `DOTNET_EnableHWIntrinsic=0` (no vectors); the tests also call each path directly where the module exposes it. To check the scalar kernel selected by the JIT, run the benchmarks with `DOTNET_JitDisasm=Absorb17Fallback`. On Arm64, disabling only SHA3 selects `PermuteScalarTwoRound`. Disabling all hardware intrinsics selects `PermuteScalarMemory` on both Arm64 and x64.

## Benchmarks

```powershell
dotnet run --project benchmarks/Nethermind.PQ.Benchmarks -c Release -- --quick
dotnet run --project benchmarks/Nethermind.PQ.Benchmarks -c Release -- --group 'SlhDsa|LeanXmss' --filter 'sign|verify'
```

One program covers the hash engines and every scheme. `--group` selects modules, `--filter` selects rows by a part of their name, `--quick` shortens the rounds. The other implementations in the tables are BouncyCastle 2.7 (managed), the system library through .NET, and OpenSSL: the benchmarks load `libcrypto` from the path in `NETHERMIND_PQ_OPENSSL`, or from the copy that comes with Git for Windows, and print NaN in its column when there is none (`--no-native` skips it, `--require-native` fails without it). The same native options apply to the leanVM verifier from `Ethereum.LeanPq`, which requires AVX2 and PCLMULQDQ on x64. On Windows, set `NETHERMIND_PQ_BENCH_PROCESSOR` to pin a logical processor.

Two optional scripts build the C and Rust implementations that the tables compare with. `scripts/build-native-baselines.ps1` downloads a C compiler (w64devkit) and the SPHINCS+ reference implementation with AVX2 and builds one library per parameter set into `artifacts/native`; the SLH-DSA tables of the benchmark then fill their last column (`NETHERMIND_PQ_NATIVE` names another folder under `artifacts`). `scripts/build-native-references.ps1` builds and times the Keccak code package (XKCP), the reference implementations of LMS and XMSS, leanSig and leanVM; the last two need a Rust toolchain. With `-Arch x86-64-v3` both scripts build for a processor without AVX-512.

Measured on a Ryzen 9 9950X3D virtual machine (12 logical processors, AVX-512), Windows 11, .NET 11; one thread. "Fastest C or Rust code" is the fastest other implementation of the scheme that was built on the same machine, compiled for its processor; "×" is how many times faster this library is. The full tables, the method and what each comparison leaves out are in [performance](docs/performance.md).

| Operation | This library | Fastest C or Rust code | × | OpenSSL 3.5 | BouncyCastle 2.7 |
|---|---:|---:|---:|---:|---:|
| SLH-DSA-SHA2-128s, key generation | 2.29 ms | 9.71 ms (SPHINCS+) | 4.2 | 28.7 ms | 60.3 ms |
| SLH-DSA-SHA2-128s, sign | 18.3 ms | 74.9 ms (SPHINCS+) | 4.1 | 219 ms | 534 ms |
| SLH-DSA-SHA2-128s, verify | 45.1 µs | 109 µs (SPHINCS+) | 2.4 | 217 µs | 475 µs |
| SLH-DSA-SHAKE-128f, sign | 2.26 ms | 4.53 ms (SPHINCS+) | 2.0 | 23.1 ms | 26.9 ms |
| SLH-DSA-SHAKE-128f, verify | 169 µs | 355 µs (SPHINCS+) | 2.1 | 1,361 µs | 1,501 µs |
| leanSPHINCS, key generation | 5.39 ms | 48.0 ms (leanVM) | 8.9 | |  |
| leanSPHINCS, sign | 5.12 ms | 92.2 ms (leanVM) | 18.0 | |  |
| leanSPHINCS, verify | 20.2 µs | 91.7 µs (leanVM) | 4.5 | |  |
| leanSig, key generation of the smallest key | 5.99 s | 8.30 s (leanSig) | 1.38 | |  |
| leanSig, sign | 234 µs | 4,367 µs (leanSig) | 18.6 | |  |
| leanSig, verify | 57.5 µs | 335 µs (leanSig) | 5.8 | |  |
| LMS (height 10, w = 4), key generation | 8.58 ms | 50.0 ms (hash-sigs) | 5.8 | | 204 ms |
| LMS (height 10, w = 4), sign | 6.34 µs | 27.5 µs (hash-sigs) | 4.3 | | 100 µs |
| LMS (height 10, w = 4), verify | 12.3 µs | 23.5 µs (hash-sigs) | 1.90 | | 105 µs |
| XMSS-SHA2_10_256, key generation | 34.6 ms | 814 ms (xmss-reference) | 24 | |  |
| XMSS-SHA2_10_256, verify | 26.6 µs | 435 µs (xmss-reference) | 16.4 | |  |
| Keccak-f[1600], eight states | 0.152 µs | 0.165 µs (XKCP) | 1.08 | | |
| Keccak-256 of eight 64-byte messages | 0.191 µs | | | 1.65 µs | 1.81 µs |
| SHA-256 of sixteen 55-byte messages | 0.133 µs | | | 1.01 µs | 2.87 µs |

Over all twelve SLH-DSA sets, key generation is 2.0 to 4.3 times faster than the SPHINCS+ code in C and 10.4 to 12.5 times faster than OpenSSL, signing 2.0 to 4.1 and 9.8 to 11.9 times, verification 1.9 to 2.6 and 4.6 to 8.0 times. OpenSSL and BouncyCastle were given the same seeds and messages and produce the same keys and signatures, and so does the Rust reference of leanSPHINCS.

To read the table:

- **One hash at a time there is no such gain.** A single SHA-256 is slower here than in OpenSSL (0.116 µs against 0.065 µs), because .NET cannot use the SHA instructions of the processor.
- **Signing of LMS and XMSS is not the same work on both sides.** The two references keep a small state and compute part of the tree again for every signature; this library keeps the tree. XMSS signing is left out of the table for that reason.
- **With AVX2 only** the order stays the same and the distances shrink; see [limits](#limits).

On one thread, and on all twelve in parentheses (this library only):

| Scheme | Key generation | Sign | Verify | Verify in a batch, each |
|---|---:|---:|---:|---:|
| leanSPHINCS | 5.39 ms (0.961 ms) | 5.12 ms (0.925 ms) | 20.2 µs | 11.6 µs (3.58 µs) |
| leanSig, production parameters | 5.99 s (0.690 s) | 234 µs | 57.5 µs | 29.1 µs (4.51 µs) |
| SLH-DSA-SHA2-128s | 2.29 ms (0.466 ms) | 18.3 ms (4.38 ms) | 45.1 µs | 26.7 µs (6.54 µs) |
| XMSS-SHA2_10_256 | 34.6 ms (4.68 ms) | 18.8 µs | 26.6 µs | |

The folder `work` is ignored by git: it is a place for side projects that build one module at a time and for downloaded test material. Nothing in the solution needs it. One optional leanSig test reads the first key of `leanEthereum/leansig-test-keys` from `work/leansig/downloads/prod-keys` when the archive has been unpacked there.

## Limits

- **Not audited**, and the three lean schemes follow drafts. Do not protect anything of value with this code yet.
- **Timing.** Chain lengths follow the public digest. Signing time also depends on the number of randomizer trials. In leanXMSS and Standard-profile `LeanSphincsN20` the starting randomizer is derived from secret material. The signer makes no constant-time guarantee.
- **State.** The stateful schemes (leanXMSS, leanSig, XMSS, LMS) are only as safe as the storage of their counter. The key objects refuse to go backwards within a process and nothing more.
- **Other processors.** The fast paths need AVX-512 (F, BW, DQ, VL). With AVX2 only, the schemes on Keccak and SHA-256 generate keys and sign 2.6 to 3.6 times slower and leanSig 1.5 to 1.7 times slower. They stay ahead of the same references built without AVX-512 (SLH-DSA 1.2 to 1.4 times faster than the SPHINCS+ code), and SLH-DSA is then still about three times faster than OpenSSL (see [performance](docs/performance.md#without-avx-512)). On Arm64 the Keccak schemes run Keccak-f[1600] two states per Neon register, with the SHA3 extension on .NET 11 (on .NET 10 without it, about twice as slow); SHA-2 and Poseidon1 run the plain code there. Nothing has been run on a big-endian machine.
- **All threads.** The numbers for twelve threads were measured on a virtual machine where they change by 15% and more from hour to hour, and where twelve busy threads cost 20 to 29% more processor time than one (see [performance](docs/performance.md#all-threads)).
- **leanVM.** The verifier follows one commit of a protocol that is still changing, and checks proofs of that commit only. It has no LeanDA blob commitments. The [measurements](docs/performance.md#leanvm-aggregate-verification) cover an Apple M2 Max (Arm64, PMULL), an AMD EPYC 7642 (x64, PCLMULQDQ) and the plain fallback on the M2 Max.
- **Not implemented:** the XMSS sets with SHAKE256 or with n = 24, the LMS sets with SHAKE256, SLH-DSA pre-hash in batch form, and the research variants (SPHINCS+C and SPHINCS-alpha as schemes of their own, SHRINCS, Gravity-SPHINCS).

## Credits and license

The leanVM verifier is a port of the Rust verifier (MIT). The rest of the library is written from the specifications. Its tests use vectors of NIST's ACVP server, of RFC 8554, of the `post-quantum-cryptography/KAT` collection, of the lean consensus specification, of ethereum/lean-xmss, of ethereum/execution-specs, of EthLib and of `NethermindEth/lean-bindings`, and keys and signatures made by the Rust reference implementation of leanSPHINCS (leanVM); the Poseidon1 constants come from the lean specification, which takes them from Plonky3. Details are in [NOTICE](NOTICE). The layout, the test and benchmark runners and the approach follow [bls-net](https://github.com/flcl42/bls-net).

Distributed under the [MIT License](LICENSE).
