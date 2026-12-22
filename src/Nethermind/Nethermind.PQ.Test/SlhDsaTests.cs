// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text.Json;
using Nethermind.PQ.SlhDsa;
using NUnit.Framework;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using BcParameters = Org.BouncyCastle.Crypto.Parameters.SlhDsaParameters;
using Params = Nethermind.PQ.SlhDsa.SlhDsaParameters;
using Slh = Nethermind.PQ.SlhDsa.SlhDsa;

namespace Nethermind.PQ.Test;

/// <summary>
/// SLH-DSA (FIPS 205): NIST ACVP vectors (a sample in Data/SlhDsaAcvpSample.json), byte-for-byte agreement with
/// BouncyCastle 2.7.0, failures, independence from threads and engine paths, the draft SP 800-230 sets, and batch
/// verification against single verification.
/// </summary>
public class SlhDsaTests
{
    [Test]
    public void ParameterTable()
    {
        // FIPS 205 Table 2: m, public key and signature bytes.
        (Params P, int M, int Pk, int Sig)[] table =
        [
            (Params.Sha2_128s, 30, 32, 7856), (Params.Shake128s, 30, 32, 7856), (Params.Sha2_128f, 34, 32, 17088), (Params.Shake128f, 34, 32, 17088),
            (Params.Sha2_192s, 39, 48, 16224), (Params.Shake192s, 39, 48, 16224), (Params.Sha2_192f, 42, 48, 35664), (Params.Shake192f, 42, 48, 35664),
            (Params.Sha2_256s, 47, 64, 29792), (Params.Shake256s, 47, 64, 29792), (Params.Sha2_256f, 49, 64, 49856), (Params.Shake256f, 49, 64, 49856),
            // Draft SP 800-230 Table 1.
            (Params.DraftSha2_128_24, 21, 32, 3856), (Params.DraftShake192_24, 32, 48, 7752), (Params.DraftShake256_24, 41, 64, 14944),
        ];
        foreach ((Params p, int m, int pk, int sig) in table)
        {
            Check.Equal(m, p.M, p.Name);
            Check.Equal(pk, p.PublicKeySize, p.Name);
            Check.Equal(sig, p.SignatureSize, p.Name);
            Check.True(Params.FromName(p.Name) == p, p.Name);
        }
        Check.Equal(12, Params.Approved.Count);
        Check.True(Params.Approved.All(p => !p.IsDraft) && Params.Draft.All(p => p.IsDraft));
        Check.Equal(35, Params.Sha2_128s.Len);
        Check.Equal(67, Params.Shake256f.Len);
        Check.Equal(68, Params.DraftShake128_24.Len);
        Check.Equal(67, Params.DraftShake192_24.Len);
        Check.Equal(133, Params.DraftShake256_24.Len);
    }

    // ------------------------------------------------------------------------------------------------ ACVP

    private static byte[] Hex(JsonElement e, string name) => Convert.FromHexString(e.GetProperty(name).GetString()!);

    /// <summary>Slow with the current SHA-2 engine: the SHA2 sets with small signatures.</summary>
    private static bool Slow(Params p) => p.HashFamily == SlhDsaHashFamily.Sha2 && p.D <= 8;

    /// <summary>
    /// The sample of NIST ACVP vectors (ACVP-Server commit c719d09b, internalProjection.json of SLH-DSA-keyGen,
    /// -sigGen and -sigVer-FIPS205; pure, pre-hash and internal interfaces). sigGen cases hold the SHA-256 of the expected
    /// signature. sigVer cases hold a recipe: the signature is regenerated from sk, additionalRandomness and the
    /// message, cut or padded to signatureLength and edited at the given offsets; it must then hash to the SHA-256
    /// of the NIST signature (so the bytes verified are exactly NIST's), and must not verify.
    /// </summary>
    [Test]
    public void AcvpSample()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Check.DataFile("SlhDsaAcvpSample.json")));
        JsonElement root = doc.RootElement;

        foreach (JsonElement t in root.GetProperty("keyGen").EnumerateArray())
        {
            Params p = Params.FromName(t.GetProperty("set").GetString()!)!;
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, Hex(t, "skSeed"), Hex(t, "skPrf"), Hex(t, "pkSeed"));
            Check.Equal(Hex(t, "pk"), key.PublicKey, $"keyGen {p.Name}");
            byte[] exported = new byte[p.PrivateKeySize];
            key.Export(exported);
            Check.Equal(Hex(t, "sk"), exported, $"keyGen sk {p.Name}");
        }

        HashSet<Params> quickDone = [];
        foreach (JsonElement t in root.GetProperty("sigGen").EnumerateArray())
        {
            Params p = Params.FromName(t.GetProperty("set").GetString()!)!;
            string kind = t.GetProperty("interface").GetString()!;
            bool preHashed = kind == "preHash";
            if (TestOptions.Quick && !preHashed && !quickDone.Add(p)) continue;
            bool external = kind == "external";
            bool deterministic = t.GetProperty("deterministic").GetBoolean();
            byte[] message = Hex(t, "message"), context = Hex(t, "context"), random = Hex(t, "additionalRandomness");
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.Import(p, Hex(t, "sk"));
            Check.Equal(Hex(t, "pk"), key.PublicKey);
            byte[] signature = new byte[p.SignatureSize];
            SlhDsaPreHash hash = preHashed ? PreHash(t.GetProperty("hashAlg").GetString()!) : default;
            if (preHashed && deterministic) key.SignPreHash(message, context, hash, signature, deterministic: true);
            else if (preHashed) key.SignPreHashWithRandomness(message, context, hash, random, signature);
            else if (!external) key.SignInternal(message, deterministic ? [] : random, signature);
            else if (deterministic) key.Sign(message, context, signature, deterministic: true);
            else key.SignWithRandomness(message, context, random, signature);
            Check.Equal(Hex(t, "signatureSha256"), SHA256.HashData(signature), $"sigGen tc {t.GetProperty("tcId")} {p.Name} {kind}");
            bool valid = preHashed ? Slh.VerifyPreHash(p, key.PublicKey, message, context, hash, signature)
                : external ? Slh.Verify(p, key.PublicKey, message, context, signature) : Slh.VerifyInternal(p, key.PublicKey, message, signature);
            if (preHashed) Check.True(!Slh.Verify(p, key.PublicKey, message, context, signature), $"sigGen tc {t.GetProperty("tcId")} pre-hash signature is not a pure one");
            if (!preHashed)
            {
                bool[] results = new bool[1];
                if (external) Slh.VerifyBatch(p, key.PublicKey, message, message.Length, context, signature, results);
                else Slh.VerifyInternalBatch(p, key.PublicKey, message, message.Length, signature, results);
                Check.True(results[0], $"sigGen tc {t.GetProperty("tcId")} batch verify");
            }
            Check.True(valid, $"sigGen tc {t.GetProperty("tcId")} verify");
        }

        foreach (JsonElement t in root.GetProperty("sigVer").EnumerateArray())
        {
            Params p = Params.FromName(t.GetProperty("set").GetString()!)!;
            bool external = t.GetProperty("interface").GetString() == "external";
            if (TestOptions.Quick && Slow(p) && t.TryGetProperty("edits", out _)) continue;
            byte[] message = Hex(t, "message"), context = Hex(t, "context"), pk = Hex(t, "pk");
            byte[] signature;
            if (t.TryGetProperty("signature", out JsonElement full)) signature = Convert.FromHexString(full.GetString()!);
            else
            {
                using SlhDsaPrivateKey key = SlhDsaPrivateKey.Import(p, Hex(t, "sk"));
                signature = new byte[p.SignatureSize];
                byte[] random = Hex(t, "additionalRandomness");
                if (external) key.SignWithRandomness(message, context, random, signature);
                else key.SignInternal(message, random, signature);
                Array.Resize(ref signature, t.GetProperty("signatureLength").GetInt32());
                foreach (JsonElement edit in t.GetProperty("edits").EnumerateArray())
                    Convert.FromHexString(edit[1].GetString()!).CopyTo(signature, edit[0].GetInt32());
            }
            Check.Equal(Hex(t, "signatureSha256"), SHA256.HashData(signature), $"sigVer tc {t.GetProperty("tcId")} rebuild");
            bool valid = external ? Slh.Verify(p, pk, message, context, signature) : Slh.VerifyInternal(p, pk, message, signature);
            Check.True(!valid, $"sigVer tc {t.GetProperty("tcId")} ({t.GetProperty("reason").GetString()}) must fail");
            if (signature.Length == p.SignatureSize)
            {
                // Through the batch as well: alone, and three times with one shared message.
                foreach (int copies in new[] { 1, 3 })
                {
                    byte[] keys = [.. Enumerable.Repeat(pk, copies).SelectMany(x => x)], sigs = [.. Enumerable.Repeat(signature, copies).SelectMany(x => x)];
                    bool[] results = new bool[copies];
                    if (external) Slh.VerifyBatch(p, keys, message, message.Length, context, sigs, results);
                    else Slh.VerifyInternalBatch(p, keys, message, message.Length, sigs, results);
                    Check.True(results.All(r => !r), $"sigVer tc {t.GetProperty("tcId")} batch of {copies} must fail");
                }
            }
        }
    }

    private static SlhDsaPreHash PreHash(string name) => name switch
    {
        "SHA2-224" => SlhDsaPreHash.Sha224,
        "SHA2-256" => SlhDsaPreHash.Sha256,
        "SHA2-384" => SlhDsaPreHash.Sha384,
        "SHA2-512" => SlhDsaPreHash.Sha512,
        "SHA2-512/224" => SlhDsaPreHash.Sha512_224,
        "SHA2-512/256" => SlhDsaPreHash.Sha512_256,
        "SHA3-224" => SlhDsaPreHash.Sha3_224,
        "SHA3-256" => SlhDsaPreHash.Sha3_256,
        "SHA3-384" => SlhDsaPreHash.Sha3_384,
        "SHA3-512" => SlhDsaPreHash.Sha3_512,
        "SHAKE-128" => SlhDsaPreHash.Shake128,
        "SHAKE-256" => SlhDsaPreHash.Shake256,
        _ => throw new ArgumentException(name),
    };

    // ------------------------------------------------------------------------------------------------ BouncyCastle

    /// <summary>A random source that hands out fixed bytes: makes BouncyCastle draw the given seeds.</summary>
    private sealed class FixedRandom(byte[] data) : IRandomGenerator
    {
        private int _position;
        public void AddSeedMaterial(byte[] seed) { }
        public void AddSeedMaterial(ReadOnlySpan<byte> seed) { }
        public void AddSeedMaterial(long seed) { }
        public void NextBytes(byte[] bytes) => NextBytes(bytes.AsSpan());
        public void NextBytes(byte[] bytes, int start, int len) => NextBytes(bytes.AsSpan(start, len));
        public void NextBytes(Span<byte> bytes)
        {
            data.AsSpan(_position, bytes.Length).CopyTo(bytes);
            _position += bytes.Length;
        }
    }

    internal static BcParameters Bc(Params p) => p.Name switch
    {
        "SLH-DSA-SHA2-128s" => BcParameters.slh_dsa_sha2_128s,
        "SLH-DSA-SHAKE-128s" => BcParameters.slh_dsa_shake_128s,
        "SLH-DSA-SHA2-128f" => BcParameters.slh_dsa_sha2_128f,
        "SLH-DSA-SHAKE-128f" => BcParameters.slh_dsa_shake_128f,
        "SLH-DSA-SHA2-192s" => BcParameters.slh_dsa_sha2_192s,
        "SLH-DSA-SHAKE-192s" => BcParameters.slh_dsa_shake_192s,
        "SLH-DSA-SHA2-192f" => BcParameters.slh_dsa_sha2_192f,
        "SLH-DSA-SHAKE-192f" => BcParameters.slh_dsa_shake_192f,
        "SLH-DSA-SHA2-256s" => BcParameters.slh_dsa_sha2_256s,
        "SLH-DSA-SHAKE-256s" => BcParameters.slh_dsa_shake_256s,
        "SLH-DSA-SHA2-256f" => BcParameters.slh_dsa_sha2_256f,
        "SLH-DSA-SHAKE-256f" => BcParameters.slh_dsa_shake_256f,
        _ => throw new ArgumentException(p.Name),
    };

    /// <summary>BouncyCastle's key pair of the seeds SK.seed ‖ SK.prf ‖ PK.seed.</summary>
    internal static AsymmetricCipherKeyPair BcKeyPair(Params p, byte[] seeds)
    {
        SlhDsaKeyPairGenerator generator = new();
        generator.Init(new SlhDsaKeyGenerationParameters(new SecureRandom(new FixedRandom(seeds)), Bc(p)));
        return generator.GenerateKeyPair();
    }

    internal static byte[] BcSign(Params p, ICipherParameters privateKey, byte[] message, byte[] context, bool deterministic)
    {
        SlhDsaSigner signer = new(Bc(p), deterministic);
        ICipherParameters key = deterministic ? privateKey : new ParametersWithRandom(privateKey, new SecureRandom());
        signer.Init(true, new ParametersWithContext(key, context));
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }

    internal static bool BcVerify(Params p, ICipherParameters publicKey, byte[] message, byte[] context, byte[] signature)
    {
        SlhDsaSigner verifier = new(Bc(p), false);
        verifier.Init(false, new ParametersWithContext(publicKey, context));
        verifier.BlockUpdate(message);
        return verifier.VerifySignature(signature);
    }

    [Test]
    public void BouncyCastle()
    {
        foreach (Params p in Params.Approved)
        {
            // BouncyCastle is slow on the small-signature sets; the quick run keeps the fast ones.
            if (TestOptions.Quick && p.D < 17) continue;
            int n = p.N;
            byte[] seeds = Check.Bytes($"slh-dsa bc seeds {p.Name}", 3 * n);
            byte[] message = Check.Bytes($"slh-dsa bc message {p.Name}", 100), context = Check.Bytes($"slh-dsa bc context {p.Name}", 17);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
            AsymmetricCipherKeyPair pair = BcKeyPair(p, seeds);
            SlhDsaPublicKeyParameters bcPublic = (SlhDsaPublicKeyParameters)pair.Public;
            SlhDsaPrivateKeyParameters bcPrivate = (SlhDsaPrivateKeyParameters)pair.Private;
            Check.Equal(bcPublic.GetEncoded(), key.PublicKey, $"BouncyCastle public key {p.Name}");
            byte[] exported = new byte[p.PrivateKeySize];
            key.Export(exported);
            Check.Equal(bcPrivate.GetEncoded(), exported, $"BouncyCastle private key {p.Name}");

            byte[] mine = new byte[p.SignatureSize];
            key.Sign(message, context, mine, deterministic: true);
            Check.Equal(BcSign(p, bcPrivate, message, context, true), mine, $"BouncyCastle deterministic signature {p.Name}");

            key.Sign(message, context, mine);
            Check.True(BcVerify(p, bcPublic, message, context, mine), $"BouncyCastle verifies ours {p.Name}");
            byte[] theirs = BcSign(p, bcPrivate, message, context, false);
            Check.True(Slh.Verify(p, key.PublicKey, message, context, theirs), $"we verify BouncyCastle's {p.Name}");
            theirs[^1] ^= 1;
            Check.True(!Slh.Verify(p, key.PublicKey, message, context, theirs));
        }
    }

    // ------------------------------------------------------------------------------------------------ failures

    [Test]
    public void Failures([Values] bool sha2) => Failures(sha2 ? Params.Sha2_128f : Params.Shake128f);

    private static void Failures(Params p)
    {
        int n = p.N;
        byte[] seeds = Check.Bytes($"slh-dsa failures {p.Name}", 3 * n);
        byte[] message = Check.Bytes("slh-dsa failures message", 33), context = Check.Bytes("slh-dsa failures context", 5);
        using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
        byte[] pk = key.PublicKey.ToArray();
        byte[] signature = new byte[p.SignatureSize];
        key.Sign(message, context, signature, deterministic: true);
        Check.True(Slh.Verify(p, pk, message, context, signature));

        byte[] changed = (byte[])message.Clone();
        changed[7] ^= 0x10;
        Check.True(!Slh.Verify(p, pk, changed, context, signature), "changed message");
        Check.True(!Slh.Verify(p, pk, message, context.AsSpan(1), signature), "changed context");
        Check.True(!Slh.Verify(p, pk, message, [], signature), "missing context");
        Check.True(!Slh.Verify(p, pk, message, new byte[256], signature), "context too long");
        int ht = n * (1 + p.K * (1 + p.A));
        foreach (int offset in new[] { 0, n - 1, n, n + n, n + (1 + p.A) * n * (p.K - 1) + n * p.A, ht, ht + p.Len * n, ht + (p.Len + p.HPrime) * n, p.SignatureSize / 2, p.SignatureSize - 1 })
        {
            byte[] bad = (byte[])signature.Clone();
            bad[offset] ^= 0x01;
            Check.True(!Slh.Verify(p, pk, message, context, bad), $"changed signature byte {offset}");
        }
        Check.True(!Slh.Verify(p, pk, message, context, signature.AsSpan(0, p.SignatureSize - 1)), "short signature");
        Check.True(!Slh.Verify(p, pk, message, context, [.. signature, 0]), "long signature");
        Check.True(!Slh.Verify(p, pk, message, context, []), "empty signature");
        byte[] otherSeeds = Check.Bytes($"slh-dsa failures other {p.Name}", 3 * n);
        using (SlhDsaPrivateKey other = SlhDsaPrivateKey.FromSeeds(p, otherSeeds[..n], otherSeeds[n..(2 * n)], otherSeeds[(2 * n)..]))
            Check.True(!Slh.Verify(p, other.PublicKey, message, context, signature), "wrong key");
        byte[] wrongRoot = (byte[])pk.Clone();
        wrongRoot[^1] ^= 0x80;
        Check.True(!Slh.Verify(p, wrongRoot, message, context, signature), "wrong PK.root");
        Params otherSet = p.HashFamily == SlhDsaHashFamily.Shake ? Params.Sha2_128f : Params.Shake128f;
        Check.True(!Slh.Verify(otherSet, pk, message, context, signature), "other parameter set");

        Check.True(!Slh.Verify(p, pk.AsSpan(1), message, context, signature), "short public key");
        Check.True(!Slh.Verify(p, [.. pk, 0], message, context, signature), "long public key");
        Check.True(!Slh.VerifyInternal(p, [], message, signature), "empty public key");
        Check.Throws<ArgumentException>(() => key.Sign(message, new byte[256], new byte[p.SignatureSize]), "context too long");
        Check.Throws<ArgumentException>(() => key.Sign(message, context, new byte[p.SignatureSize - 1]), "signature buffer too short");
        Check.Throws<ArgumentException>(() => key.SignWithRandomness(message, context, new byte[n - 1], new byte[p.SignatureSize]), "short randomness");
        Check.Throws<ArgumentException>(() => SlhDsaPrivateKey.FromSeeds(p, seeds[..(n - 1)], seeds[n..(2 * n)], seeds[(2 * n)..]), "short seed");
        Check.Throws<ArgumentException>(() => SlhDsaPrivateKey.Import(p, new byte[4 * n - 1]), "short private key");

        // Hedged signatures differ and verify; the internal interface over M' is the external one over M.
        byte[] hedged1 = new byte[p.SignatureSize], hedged2 = new byte[p.SignatureSize];
        key.Sign(message, context, hedged1);
        key.Sign(message, context, hedged2);
        Check.True(!hedged1.AsSpan().SequenceEqual(hedged2));
        Check.True(Slh.Verify(p, pk, message, context, hedged1) && Slh.Verify(p, pk, message, context, hedged2));
        byte[] encoded = [0, (byte)context.Length, .. context, .. message];
        byte[] viaInternal = new byte[p.SignatureSize];
        key.SignInternal(encoded, [], viaInternal);
        Check.Equal(signature, viaInternal, "internal interface over M'");
        Check.True(Slh.VerifyInternal(p, pk, encoded, signature));
        Check.True(!Slh.VerifyInternal(p, pk, message, signature), "domain separation");
        key.SignInternal(message, [], viaInternal);
        Check.True(Slh.VerifyInternal(p, pk, message, viaInternal));
        Check.True(!Slh.Verify(p, pk, message.AsSpan(2), message.AsSpan(0, 0), viaInternal));

        // Export and import give the same key.
        byte[] exported = new byte[p.PrivateKeySize];
        key.Export(exported);
        using (SlhDsaPrivateKey imported = SlhDsaPrivateKey.Import(p, exported))
        {
            Check.Equal(pk, imported.PublicKey);
            byte[] again = new byte[p.SignatureSize];
            imported.Sign(message, context, again, deterministic: true);
            Check.Equal(signature, again);
        }

        SlhDsaPrivateKey disposed = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
        disposed.Dispose();
        Check.Throws<ObjectDisposedException>(() => disposed.Sign(message, context, new byte[p.SignatureSize]), "disposed");
        Check.Throws<ObjectDisposedException>(() => _ = disposed.PublicKey.Length, "disposed");
        Check.Throws<ObjectDisposedException>(() => disposed.Export(new byte[4 * n]), "disposed");
    }

    // ------------------------------------------------------------------------------------------------ threads and engines

    [Test]
    public void Parallelism()
    {
        Params[] sets = TestOptions.Quick
            ? [Params.Shake128f, Params.Sha2_128f, Params.Shake192s]
            : [Params.Shake128f, Params.Sha2_128f, Params.Shake192s, Params.Shake256f, Params.Sha2_192f, Params.Shake128s, Params.Sha2_256f];
        foreach (Params p in sets)
        {
            int n = p.N;
            byte[] seeds = Check.Bytes($"slh-dsa threads {p.Name}", 3 * n);
            byte[] message = Check.Bytes("slh-dsa threads message", 50);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
            byte[] reference = new byte[p.SignatureSize];
            key.Sign(message, [], reference, deterministic: true);
            foreach (int threads in new[] { 2, 3, 7, 0 })
            {
                using SlhDsaPrivateKey other = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..], threads);
                Check.Equal(key.PublicKey, other.PublicKey, $"{p.Name} key generation with {threads} threads");
                byte[] signature = new byte[p.SignatureSize];
                other.Sign(message, [], signature, deterministic: true, maxDegreeOfParallelism: threads);
                Check.Equal(reference, signature, $"{p.Name} signature with {threads} threads");
            }
        }
    }

    [Test]
    public void EnginePaths()
    {
        foreach (Params p in new[] { Params.Shake128f, Params.Shake192f, Params.Sha2_128f, Params.Sha2_192f })
        {
            int n = p.N;
            byte[] seeds = Check.Bytes($"slh-dsa engines {p.Name}", 3 * n);
            byte[] message = Check.Bytes("slh-dsa engines message", 20);
            byte[] reference = new byte[p.SignatureSize], signature = new byte[p.SignatureSize];
            byte[] pk;
            using (SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]))
            {
                key.Sign(message, [], reference, deterministic: true);
                pk = key.PublicKey.ToArray();
            }
            int keccak = SlhDsaCalibration.Keccak, sha256 = SlhDsaCalibration.Sha256Limit, sha512 = SlhDsaCalibration.Sha512Limit;
            try
            {
                // Paths: many states at once always (limit 0), one state at a time always (limit = width), and each
                // Keccak engine path the machine has.
                List<(string Name, Action Set)> settings =
                [
                    ("batched", () => { SlhDsaCalibration.Keccak = 0; SlhDsaCalibration.Sha256Limit = 0; SlhDsaCalibration.Sha512Limit = 0; }),
                    ("single", () => { SlhDsaCalibration.Keccak = 8; SlhDsaCalibration.Sha256Limit = 16; SlhDsaCalibration.Sha512Limit = 8; }),
                ];
                if (p.HashFamily == SlhDsaHashFamily.Shake)
                {
                    settings.Add(("keccak scalar", () => { SlhDsaCalibration.Keccak = 0; SlhDsaShakeBatch.KeccakPath = 1; }));
                    if (Avx2.IsSupported) settings.Add(("keccak avx2", () => { SlhDsaCalibration.Keccak = 0; SlhDsaShakeBatch.KeccakPath = 2; }));
                    if (Avx512F.IsSupported) settings.Add(("keccak avx512", () => { SlhDsaCalibration.Keccak = 0; SlhDsaShakeBatch.KeccakPath = 3; }));
                }
                else
                {
                    settings.Add(("sha2 scalar", () => { SlhDsaCalibration.Sha256Limit = 0; SlhDsaCalibration.Sha512Limit = 0; SlhDsaSha2.Path = 1; }));
                    if (Avx2.IsSupported) settings.Add(("sha2 avx2", () => { SlhDsaCalibration.Sha256Limit = 0; SlhDsaCalibration.Sha512Limit = 0; SlhDsaSha2.Path = 2; }));
                    if (Avx512F.IsSupported && Avx512BW.IsSupported) settings.Add(("sha2 avx512", () => { SlhDsaCalibration.Sha256Limit = 0; SlhDsaCalibration.Sha512Limit = 0; SlhDsaSha2.Path = 3; }));
                }
                foreach ((string name, Action set) in settings)
                {
                    set();
                    using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..]);
                    Check.Equal(pk, key.PublicKey, $"{p.Name} key, {name}");
                    key.Sign(message, [], signature, deterministic: true);
                    Check.Equal(reference, signature, $"{p.Name} signature, {name}");
                    Check.True(Slh.Verify(p, pk, message, [], signature), $"{p.Name} verify, {name}");
                    signature[100] ^= 1;
                    Check.True(!Slh.Verify(p, pk, message, [], signature), $"{p.Name} reject, {name}");
                    bool[] results = new bool[3];
                    Slh.VerifyBatch(p, [.. pk, .. pk, .. pk], message, message.Length, [], [.. reference, .. signature, .. reference], results);
                    Check.True(results[0] && !results[1] && results[2], $"{p.Name} batch, {name}");
                }
            }
            finally
            {
                SlhDsaCalibration.Keccak = keccak;
                SlhDsaCalibration.Sha256Limit = sha256;
                SlhDsaCalibration.Sha512Limit = sha512;
                SlhDsaShakeBatch.KeccakPath = 0;
                SlhDsaSha2.Path = 0;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ batch verification

    /// <summary>
    /// <see cref="SlhDsa.VerifyBatch"/> against <see cref="SlhDsa.Verify"/> for every entry: valid signatures of
    /// different keys, one changed byte in R, in a FORS secret and a FORS path, in each layer's WOTS+ part and path,
    /// wrong messages and wrong keys; batch sizes around the group width; the wrong context, the shared-message
    /// form, the internal interface, thread counts and the argument checks.
    /// </summary>
    [Test]
    public void BatchVerification()
    {
        Params[] sets = TestOptions.Quick
            ? [Params.Sha2_128f, Params.Shake128f, Params.Sha2_192f, Params.Sha2_128s]
            : [.. Params.Approved];
        foreach (Params p in sets) Batch(p);
        Batch(new Params("test-SHAKE-lgw2-d2", SlhDsaHashFamily.Shake, 32, 10, 2, 4, 12, 2, 5, true));
        Batch(new Params("test-SHA2-lgw3-d1", SlhDsaHashFamily.Sha2, 24, 6, 1, 7, 9, 3, 3, true));
        Batch(new Params("test-SHA2-lgw2-d2", SlhDsaHashFamily.Sha2, 16, 8, 2, 5, 6, 2, 1, true));
    }

    private static void SameResults(bool[] want, bool[] got, string label) =>
        Check.True(want.AsSpan().SequenceEqual(got), $"{label}: want {string.Concat(want.Select(x => x ? '1' : '0'))}, got {string.Concat(got.Select(x => x ? '1' : '0'))}");

    private static void Batch(Params p)
    {
        int n = p.N, sigSize = p.SignatureSize, pkSize = p.PublicKeySize, messageLength = 33;
        const int keyCount = 5, baseCount = 8;
        byte[] context = Check.Bytes($"slh-dsa batch context {p.Name}", 6);
        byte[][] keys = new byte[keyCount][];
        (int Key, byte[] Message, byte[] Signature)[] bases = new (int Key, byte[] Message, byte[] Signature)[baseCount];
        byte[][] shared = new byte[keyCount][];
        byte[] sharedMessage = Check.Bytes($"slh-dsa batch shared {p.Name}", messageLength);
        for (int i = 0; i < keyCount; i++)
        {
            byte[] seeds = Check.Bytes($"slh-dsa batch key {i} {p.Name}", 3 * n);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..], 0);
            keys[i] = key.PublicKey.ToArray();
            for (int b = i; b < baseCount; b += keyCount)
            {
                byte[] message = Check.Bytes($"slh-dsa batch message {b} {p.Name}", messageLength);
                byte[] signature = new byte[sigSize];
                key.SignWithRandomness(message, context, Check.Bytes($"slh-dsa batch random {b}", n), signature, 0);
                bases[b] = (i, message, signature);
            }
            shared[i] = new byte[sigSize];
            key.Sign(sharedMessage, context, shared[i], deterministic: true, maxDegreeOfParallelism: 0);
        }

        // Variants: valid, R, a FORS secret, a FORS path node, each layer's WOTS+ part and path, message, key.
        int ht = n * (1 + p.K * (1 + p.A)), layerBytes = (p.Len + p.HPrime) * n;
        List<(string Name, int Offset)> edits = [("valid", -1), ("R", n / 2), ("FORS secret", n + (p.K / 2) * (p.A + 1) * n + 3), ("FORS path", n + (p.K - 1) * (p.A + 1) * n + p.A * n)];
        for (int layer = 0; layer < p.D; layer++)
        {
            edits.Add(($"WOTS layer {layer}", ht + layer * layerBytes + (layer * 7 % p.Len) * n + layer % n));
            edits.Add(($"path layer {layer}", ht + layer * layerBytes + (p.Len + layer % p.HPrime) * n + 1));
        }
        edits.Add(("message", -2));
        edits.Add(("key", -3));
        List<(string Name, byte[] Pk, byte[] Message, byte[] Signature)> entries = [];
        for (int e = 0; e < edits.Count; e++)
        {
            for (int copy = 0; copy < 2; copy++)
            {
                (int keyIndex, byte[]? message, byte[]? signature) = bases[(e + 3 * copy) % baseCount];
                byte[] pk = keys[keyIndex], m = message, sig = signature;
                (string name, int offset) = edits[e];
                if (offset >= 0)
                {
                    sig = (byte[])signature.Clone();
                    sig[offset] ^= (byte)(1 << (e % 8));
                }
                else if (offset == -2)
                {
                    m = (byte[])message.Clone();
                    m[e % messageLength] ^= 0x40;
                }
                else if (offset == -3) pk = keys[(keyIndex + 1) % keyCount];
                entries.Add((name, pk, m, sig));
                // Valid signatures more often, so that most groups mix valid and invalid ones.
                if (copy == 0) entries.Add(("valid", keys[keyIndex], message, signature));
            }
        }
        // A deterministic shuffle.
        (string Name, byte[] Pk, byte[] Message, byte[] Signature)[] all = [.. entries];
        new Random(p.Name.Length * 1009 + p.N * 31 + p.D).Shuffle(all);

        bool[] expected = all.Select(x => Slh.Verify(p, x.Pk, x.Message, context, x.Signature)).ToArray();
        for (int i = 0; i < all.Length; i++)
            Check.True(expected[i] == (all[i].Name == "valid"), $"{p.Name} single verify of {all[i].Name}");

        (byte[] Keys, byte[] Messages, byte[] Signatures) Pack(int first, int count)
        {
            byte[] k = new byte[count * pkSize], m = new byte[count * messageLength], s = new byte[count * sigSize];
            for (int i = 0; i < count; i++)
            {
                (string Name, byte[] Pk, byte[] Message, byte[] Signature) x = all[(first + i) % all.Length];
                x.Pk.CopyTo(k, i * pkSize);
                x.Message.CopyTo(m, i * messageLength);
                x.Signature.CopyTo(s, i * sigSize);
            }
            return (k, m, s);
        }

        foreach (int size in new[] { 1, 2, 7, 15, 16, 17, 33, all.Length })
        {
            int first = size == all.Length ? 0 : size * 5 % all.Length;
            (byte[]? k, byte[]? m, byte[]? s) = Pack(first, size);
            bool[] want = Enumerable.Range(0, size).Select(i => expected[(first + i) % all.Length]).ToArray();
            foreach (int threads in size == all.Length ? new[] { 1, 2, 3, 0 } : new[] { 1, 0 })
            {
                bool[] results = new bool[size];
                Slh.VerifyBatch(p, k, m, messageLength, context, s, results, threads);
                SameResults(want, results, $"{p.Name} batch of {size}, {threads} threads");
            }
        }

        // The wrong context: what Verify says for each entry with that context (false throughout).
        {
            (byte[]? k, byte[]? m, byte[]? s) = Pack(0, all.Length);
            byte[] other = context[..5];
            bool[] results = new bool[all.Length];
            Slh.VerifyBatch(p, k, m, messageLength, other, s, results);
            SameResults(all.Select(x => Slh.Verify(p, x.Pk, x.Message, other, x.Signature)).ToArray(), results, $"{p.Name} batch, wrong context");
            Check.True(results.All(r => !r), $"{p.Name} batch, wrong context rejects all");
            Slh.VerifyBatch(p, k, m, messageLength, new byte[256], s, results);
            Check.True(results.All(r => !r), $"{p.Name} batch, context too long");
        }

        // The shared-message form: signatures of one message by different keys, some changed.
        {
            int count = 19;
            byte[] k = new byte[count * pkSize], s = new byte[count * sigSize];
            bool[] want = new bool[count];
            for (int i = 0; i < count; i++)
            {
                int keyIndex = i % keyCount;
                byte[] sig = (byte[])shared[keyIndex].Clone();
                byte[] pk = keys[i % 7 == 3 ? (keyIndex + 2) % keyCount : keyIndex];
                if (i % 4 == 1) sig[(i * 977) % sigSize] ^= 0x08;
                pk.CopyTo(k, i * pkSize);
                sig.CopyTo(s, i * sigSize);
                want[i] = Slh.Verify(p, pk, sharedMessage, context, sig);
            }
            Check.True(want.Count(x => x) > 0 && want.Count(x => !x) > 0, $"{p.Name} shared message mix");
            foreach (int threads in new[] { 1, 0 })
            {
                bool[] results = new bool[count];
                Slh.VerifyBatch(p, k, sharedMessage, messageLength, context, s, results, threads);
                SameResults(want, results, $"{p.Name} shared message batch, {threads} threads");
            }
        }

        // The internal interface over M' = 0 || |ctx| || ctx || M is the pure one over M.
        {
            int count = 9;
            (byte[]? k, byte[] _, byte[]? s) = Pack(4, count);
            byte[] encoded = new byte[count * (2 + context.Length + messageLength)];
            int stride = 2 + context.Length + messageLength;
            for (int i = 0; i < count; i++)
            {
                byte[] m = all[(4 + i) % all.Length].Message;
                byte[] e = [0, (byte)context.Length, .. context, .. m];
                e.CopyTo(encoded, i * stride);
            }
            bool[] results = new bool[count];
            Slh.VerifyInternalBatch(p, k, encoded, stride, s, results);
            SameResults(Enumerable.Range(0, count).Select(i => expected[(4 + i) % all.Length]).ToArray(), results, $"{p.Name} internal batch");
        }

        if (p == Params.Sha2_128f || p == Params.Shake128f)
        {
            (byte[]? k, byte[]? m, byte[]? s) = Pack(0, 3);
            bool[] results = new bool[3];
            Check.Throws<ArgumentException>(() => Slh.VerifyBatch(p, k.AsSpan(1), m, messageLength, context, s, new bool[3]), "batch: short keys");
            Check.Throws<ArgumentException>(() => Slh.VerifyBatch(p, k, m, messageLength, context, s.AsSpan(1), new bool[3]), "batch: short signatures");
            Check.Throws<ArgumentException>(() => Slh.VerifyBatch(p, k, m.AsSpan(1), messageLength, context, s, new bool[3]), "batch: short messages");
            Check.Throws<ArgumentException>(() => Slh.VerifyBatch(p, k, m, messageLength, context, s, new bool[2]), "batch: count");
            Check.Throws<ArgumentOutOfRangeException>(() => Slh.VerifyBatch(p, k, m, -1, context, s, new bool[3]), "batch: negative length");
            foreach (byte[] input in new[] { k, m, s })
                Check.Throws<ArgumentException>(() => Slh.VerifyBatch(p, k, m, messageLength, context, s, MemoryMarshal.Cast<byte, bool>(input.AsSpan(0, 3))), "batch: results overlap an input");
            Slh.VerifyBatch(p, [], [], messageLength, context, [], []);
            Check.True(true, "batch: empty");
        }
    }

    // ------------------------------------------------------------------------------------------------ draft sets

    /// <summary>
    /// The machinery that the draft SP 800-230 sets need and the approved sets do not exercise (w = 4 and 8, one
    /// layer, no tree index bits), on small sets of the same shape; then, in the full run, one real draft set.
    /// These check self-consistency only: no other implementation of the draft sets was available.
    /// </summary>
    [Test]
    public void DraftMachinery()
    {
        Params[] small =
        [
            new("test-SHAKE-lgw2-d1", SlhDsaHashFamily.Shake, 16, 8, 1, 6, 6, 2, 1, true),
            new("test-SHA2-lgw2-d1", SlhDsaHashFamily.Sha2, 16, 7, 1, 5, 6, 2, 1, true),
            new("test-SHA2-lgw3-d1", SlhDsaHashFamily.Sha2, 24, 6, 1, 7, 9, 3, 3, true),
            new("test-SHAKE-lgw3-d1", SlhDsaHashFamily.Shake, 24, 9, 1, 13, 4, 3, 3, true),
            new("test-SHAKE-lgw2-d2", SlhDsaHashFamily.Shake, 32, 10, 2, 4, 12, 2, 5, true),
        ];
        foreach (Params p in small) RoundTrip(p, [1, 3, 0]);
        if (!TestOptions.Quick) RoundTrip(Params.DraftShake128_24, [0]);
    }

    private static void RoundTrip(Params p, int[] threads)
    {
        int n = p.N;
        byte[] seeds = Check.Bytes($"slh-dsa draft {p.Name}", 3 * n);
        byte[] message = Check.Bytes("slh-dsa draft message", 40), context = Check.Bytes("slh-dsa draft context", 3);
        byte[]? pk = null, reference = null;
        foreach (int t in threads)
        {
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seeds[..n], seeds[n..(2 * n)], seeds[(2 * n)..], t);
            byte[] signature = new byte[p.SignatureSize];
            key.Sign(message, context, signature, deterministic: true, maxDegreeOfParallelism: t);
            if (pk is null)
            {
                pk = key.PublicKey.ToArray();
                reference = signature;
            }
            Check.Equal(pk, key.PublicKey, $"{p.Name} key, {t} threads");
            Check.Equal(reference!, signature, $"{p.Name} signature, {t} threads");
        }
        Check.True(Slh.Verify(p, pk!, message, context, reference!), $"{p.Name} verify");
        foreach (int offset in new[] { 0, n, p.SignatureSize / 2, p.SignatureSize - 1 })
        {
            byte[] bad = (byte[])reference!.Clone();
            bad[offset] ^= 4;
            Check.True(!Slh.Verify(p, pk!, message, context, bad), $"{p.Name} changed byte {offset}");
        }
        Check.True(!Slh.Verify(p, pk!, message, [], reference!), $"{p.Name} changed context");
    }
}
