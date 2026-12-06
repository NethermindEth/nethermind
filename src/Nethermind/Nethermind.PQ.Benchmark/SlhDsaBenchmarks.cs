using Nethermind.PQ.SlhDsa;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using BcParameters = Org.BouncyCastle.Crypto.Parameters.SlhDsaParameters;
using Params = Nethermind.PQ.SlhDsa.SlhDsaParameters;

/// <summary>
/// SLH-DSA (FIPS 205) key generation, signing and verification for the twelve approved parameter sets: this library
/// on one thread and on all threads, BouncyCastle, and OpenSSL (libcrypto 3.5 through P/Invoke, see OpenSsl.cs).
/// All columns use the same key (from the same seeds), message and empty context; signing is deterministic. Before
/// timing, the public keys and signatures of the other libraries are compared with ours. The row "verify, 64 at
/// once" is SlhDsa.VerifyBatch, per signature, next to the single verify of the same run.
/// </summary>
internal static class SlhDsaBenchmarks
{
    internal static void Run()
    {
        OpenSsl? openSsl = null;
        string status = "OpenSSL skipped (--no-native)";
        if (!BenchmarkOptions.NoNative)
        {
            openSsl = OpenSsl.TryLoad(out status);
            if (openSsl is null && BenchmarkOptions.RequireNative) throw new InvalidOperationException(status);
        }
        Console.WriteLine();
        // The library measures these once per process; a run of at most that many hashes goes one at a time.
        Console.WriteLine($"# one-at-a-time limits measured in this process (Keccak, SHA-256, SHA-512): {SlhDsaCalibration.Keccak}, {SlhDsaCalibration.Sha256Limit}, {SlhDsaCalibration.Sha512Limit}");
        bool reference = SphincsPlusNative.TryLoad(Params.Sha2_128s.Name) is not null;
        Console.WriteLine($"SLH-DSA: {status}; SPHINCS+ AVX2 reference {(reference ? "found" : "not built (scripts/build-native-baselines.ps1)")}; all threads = {Environment.ProcessorCount}.");
        WarmUpThreads();
        foreach (Params p in Params.Approved) RunSet(p, openSsl);
    }

    /// <summary>
    /// Runs multithreaded key generation and signing for a while on each of the three engine combinations (SHAKE,
    /// SHA-256 only, SHA-256 with SHA-512), so that the thread pool has its threads and the JIT has compiled the
    /// parallel paths fully before the first "all threads" column is timed. Without this the first set measured
    /// slower on all threads than on one, while the same code timed alone scaled about sixfold.
    /// </summary>
    private static void WarmUpThreads()
    {
        foreach (Params p in new[] { Params.Shake128f, Params.Sha2_128f, Params.Sha2_192f })
        {
            byte[] seed = new byte[p.N], signature = new byte[p.SignatureSize];
            long end = Environment.TickCount64 + 400;
            while (Environment.TickCount64 < end)
            {
                using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, seed, seed, seed, 0);
                key.Sign([1, 2, 3], [], signature, deterministic: true, maxDegreeOfParallelism: 0);
            }
        }
    }

    private static void RunSet(Params p, OpenSsl? openSsl)
    {
        if (!BenchmarkOptions.Matches(p.Name) && !BenchmarkOptions.Matches("keygen") && !BenchmarkOptions.Matches("sign") && !BenchmarkOptions.Matches("verify")) return;
        int n = p.N;
        byte[] seeds = new byte[3 * n];
        new Random(205).NextBytes(seeds);
        byte[] message = new byte[64];
        new Random(1).NextBytes(message);
        byte[] context = [];
        byte[] skSeed = seeds[..n], skPrf = seeds[n..(2 * n)], pkSeed = seeds[(2 * n)..];

        using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, skSeed, skPrf, pkSeed);
        byte[] pk = key.PublicKey.ToArray();
        byte[] signature = new byte[p.SignatureSize], scratch = new byte[p.SignatureSize];
        key.Sign(message, context, signature, deterministic: true);

        BcParameters bcParameters = Bc(p);
        AsymmetricCipherKeyPair bcPair = BcKeyPair(bcParameters, seeds);
        OpenSsl.Key? osslKey = openSsl?.KeyFromSeed(p.Name, seeds);
        SphincsPlusNative? reference = SphincsPlusNative.TryLoad(p.Name);
        byte[] referencePk = new byte[2 * n], referenceSk = new byte[4 * n], referenceSignature = new byte[p.SignatureSize];
        try
        {
            List<string> problems = [];
            if (reference is not null)
            {
                // SPHINCS+ of round 3.1: the same keys as FIPS 205, other signatures (see SphincsPlusNative).
                reference.KeyPair(seeds, referencePk, referenceSk);
                if (!referencePk.AsSpan().SequenceEqual(pk)) problems.Add("SPHINCS+ reference public key differs");
                reference.Sign(message, referenceSk, referenceSignature);
                if (!reference.Verify(referenceSignature, message, referencePk)) problems.Add("SPHINCS+ reference rejects its own signature");
            }
            if (!((SlhDsaPublicKeyParameters)bcPair.Public).GetEncoded().AsSpan().SequenceEqual(pk)) problems.Add("BouncyCastle public key differs");
            if (!BcSign(bcParameters, bcPair.Private, message, context).AsSpan().SequenceEqual(signature)) problems.Add("BouncyCastle signature differs");
            if (osslKey is not null)
            {
                if (!osslKey.PublicKey.AsSpan().SequenceEqual(pk)) problems.Add("OpenSSL public key differs");
                int length = osslKey.Sign(message, context, scratch, deterministic: true);
                if (length != p.SignatureSize || !scratch.AsSpan().SequenceEqual(signature)) problems.Add("OpenSSL signature differs");
                if (!osslKey.Verify(message, context, signature)) problems.Add("OpenSSL rejects our signature");
            }
            Bench.Header($"{p.Name}: microseconds per call ({(problems.Count == 0 ? "keys and signatures agree" : "MISMATCH: " + string.Join("; ", problems))})",
                "this (1 thread)", $"this ({Environment.ProcessorCount} threads)", "BouncyCastle", "OpenSSL", "SPHINCS+ AVX2 reference");

            Bench.Row($"{p.Name} keygen",
                () => SlhDsaPrivateKey.FromSeeds(p, skSeed, skPrf, pkSeed).Dispose(),
                () => SlhDsaPrivateKey.FromSeeds(p, skSeed, skPrf, pkSeed, 0).Dispose(),
                () => BcKeyPair(bcParameters, seeds),
                osslKey is null ? null : () => openSsl!.KeyFromSeed(p.Name, seeds).Dispose(),
                reference is null ? null : () => reference.KeyPair(seeds, referencePk, referenceSk));
            Bench.Row($"{p.Name} sign",
                () => key.Sign(message, context, scratch, deterministic: true),
                () => key.Sign(message, context, scratch, deterministic: true, maxDegreeOfParallelism: 0),
                () => BcSign(bcParameters, bcPair.Private, message, context),
                osslKey is null ? null : () => osslKey.Sign(message, context, scratch, deterministic: true),
                reference is null ? null : () => reference.Sign(message, referenceSk, referenceSignature));
            Bench.Row($"{p.Name} verify",
                () => SlhDsa.Verify(p, pk, message, context, signature),
                null,
                () => BcVerify(bcParameters, bcPair.Public, message, context, signature),
                osslKey is null ? null : () => osslKey.Verify(message, context, signature),
                reference is null ? null : () => reference.Verify(referenceSignature, message, referencePk));
            BatchRow(p, seeds, context);
        }
        finally
        {
            osslKey?.Dispose();
        }
    }

    /// <summary>
    /// SlhDsa.VerifyBatch over 64 signatures (eight keys, signature i by key i mod 8, 64 messages of 64 bytes),
    /// in microseconds per signature, on one thread and on all threads. The other libraries have no batch.
    /// </summary>
    private static void BatchRow(Params p, byte[] seeds, byte[] context)
    {
        const int count = 64, keyCount = 8, messageLength = 64;
        string name = $"{p.Name} verify, {count} at once";
        if (!BenchmarkOptions.Matches(name)) return;
        int n = p.N, pkSize = p.PublicKeySize, sigSize = p.SignatureSize;
        byte[] keys = new byte[count * pkSize], messages = new byte[count * messageLength], signatures = new byte[count * sigSize];
        new Random(2).NextBytes(messages);
        for (int j = 0; j < keyCount; j++)
        {
            byte[] keySeeds = (byte[])seeds.Clone();
            keySeeds[0] ^= (byte)(j + 1);
            keySeeds[2 * n] ^= (byte)(j + 1);
            using SlhDsaPrivateKey key = SlhDsaPrivateKey.FromSeeds(p, keySeeds[..n], keySeeds[n..(2 * n)], keySeeds[(2 * n)..], 0);
            for (int i = j; i < count; i += keyCount)
            {
                key.PublicKey.CopyTo(keys.AsSpan(i * pkSize));
                key.Sign(messages.AsSpan(i * messageLength, messageLength), context, signatures.AsSpan(i * sigSize, sigSize), deterministic: true, maxDegreeOfParallelism: 0);
            }
        }
        bool[] results = new bool[count];
        SlhDsa.VerifyBatch(p, keys, messages, messageLength, context, signatures, results);
        if (!results.All(r => r)) throw new InvalidOperationException($"{p.Name}: the batch rejects valid signatures.");
        double one = Bench.Time(() => SlhDsa.VerifyBatch(p, keys, messages, messageLength, context, signatures, results)) / count;
        double all = Bench.Time(() => SlhDsa.VerifyBatch(p, keys, messages, messageLength, context, signatures, results, 0)) / count;
        System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
        Console.WriteLine($"{name},{one.ToString("F3", c)},{all.ToString("F3", c)},NaN,NaN,NaN");
    }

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
            data.AsSpan(_position % data.Length, bytes.Length).CopyTo(bytes);
            _position += bytes.Length;
        }
    }

    private static BcParameters Bc(Params p) => p.Name switch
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

    private static AsymmetricCipherKeyPair BcKeyPair(BcParameters p, byte[] seeds)
    {
        SlhDsaKeyPairGenerator generator = new();
        generator.Init(new SlhDsaKeyGenerationParameters(new SecureRandom(new FixedRandom(seeds)), p));
        return generator.GenerateKeyPair();
    }

    private static byte[] BcSign(BcParameters p, ICipherParameters privateKey, byte[] message, byte[] context)
    {
        SlhDsaSigner signer = new(p, true);
        signer.Init(true, new ParametersWithContext(privateKey, context));
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }

    private static bool BcVerify(BcParameters p, ICipherParameters publicKey, byte[] message, byte[] context, byte[] signature)
    {
        SlhDsaSigner verifier = new(p, false);
        verifier.Init(false, new ParametersWithContext(publicKey, context));
        verifier.BlockUpdate(message);
        return verifier.VerifySignature(signature);
    }
}
