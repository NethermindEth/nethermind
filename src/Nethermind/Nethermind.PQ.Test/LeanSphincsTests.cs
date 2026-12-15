using System.Diagnostics;
using System.Numerics;
using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// leanSPHINCS: byte-for-byte agreement with the plain second implementation of <see cref="LeanSphincsReference"/>
/// (written from the specification text, on BouncyCastle's Keccak-256), the permutation counts and the success
/// probability of the counter search that the specification states, failures, engine paths and thread counts.
/// </summary>
internal static class LeanSphincsTests
{
    internal static void Run()
    {
        Sizes();
        EncodingCheck();
        Failures();
        AgreesWithReference();
        PermutationCounts();
        GrindProbability();
        EnginePaths();
        Parallelism();
        BatchVerification();
    }

    private static byte[] Seed(int i) => Check.Bytes($"leanSPHINCS test seed {i}", LeanSphincs.SeedSize);

    private static byte[] Message(int i) => Check.Bytes($"leanSPHINCS test message {i}", LeanSphincs.MessageSize);

    private static byte[] Sign(LeanSphincsPrivateKey key, byte[] message, int threads = 1)
    {
        byte[] signature = new byte[LeanSphincs.SignatureSize];
        key.Sign(message, signature, threads);
        return signature;
    }

    private static void Sizes()
    {
        Check.Equal(32, LeanSphincs.PublicKeySize, "public key size");
        Check.Equal(32, LeanSphincs.SeedSize, "secret key size");
        Check.Equal(7740, LeanSphincs.SignatureSize, "signature size (Section 6.4)");
        Check.Equal(7740, LeanSphincsReference.SignatureSize, "signature size of the reference");
        // R (16), FORS (24 * 11 * 16 = 4,224), then each layer: counter (4), 64 chain values, path of 8, 8, 10.
        Check.Equal(4240, LeanSphincs.LayerOffset(0), "layer 0 offset");
        Check.Equal(4240 + 4 + 1024 + 8 * 16, LeanSphincs.LayerOffset(1), "layer 1 offset");
        Check.Equal(4240 + 2 * (4 + 1024 + 8 * 16), LeanSphincs.LayerOffset(2), "layer 2 offset");
        Check.Equal(LeanSphincs.SignatureSize, LeanSphincs.LayerOffset(2) + 4 + 1024 + 10 * 16, "layer 2 ends the signature");
    }

    /// <summary>The vector test of a valid encoding against the scalar one, on random lanes and on lanes made valid.</summary>
    private static void EncodingCheck()
    {
        Random random = new(5);
        ulong[] state = new ulong[200];
        for (int round = 0; round < 2000; round++)
        {
            for (int i = 0; i < 16; i++) state[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
            // Make some states valid: digits all 2 have sum 128.
            for (int k = 0; k < 8; k++)
                if (random.Next(3) == 0) { state[k] = 0xAAAAAAAAAAAAAAAAUL; state[8 + k] = 0xAAAAAAAAAAAAAAAAUL; }
            if (round % 7 == 0) { state[3] = 0x5555555555555555UL; state[11] = 0xFFFFFFFFFFFFFFFFUL; } // 32 + 96
            uint expected = 0;
            for (int k = 0; k < 8; k++)
            {
                int sum = 0;
                for (int b = 0; b < 64; b += 2) sum += (int)((state[k] >> b) & 3) + (int)((state[8 + k] >> b) & 3);
                if (sum == 128) expected |= 1u << k;
            }
            Check.Equal(expected, LeanSphincsLanes.ValidEncodings(ref state[0], 128), "vector encoding test");
            Check.Equal(expected, LeanSphincsLanes.ValidEncodingsScalar(ref state[0], 128), "scalar encoding test");
        }
    }

    private static void Failures()
    {
        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(Seed(100));
        using LeanSphincsPrivateKey other = LeanSphincsPrivateKey.FromSeed(Seed(101));
        byte[] publicKey = key.PublicKey.ToArray(), message = Message(100);
        byte[] signature = Sign(key, message);
        Check.True(LeanSphincs.Verify(publicKey, message, signature), "valid signature");
        Check.Equal(signature, Sign(key, message), "deterministic");

        byte[] changed = (byte[])message.Clone();
        changed[31] ^= 1;
        Check.True(!LeanSphincs.Verify(publicKey, changed, signature), "changed message");
        Check.True(!LeanSphincs.Verify(other.PublicKey, message, signature), "wrong key");
        Check.True(!LeanSphincs.Verify([.. publicKey.AsSpan(16), .. publicKey.AsSpan(0, 16)], message, signature), "public key with the root before the seed");
        byte[] wrongSeed = (byte[])publicKey.Clone();
        wrongSeed[0] ^= 0x80;
        Check.True(!LeanSphincs.Verify(wrongSeed, message, signature), "changed PK.seed");
        byte[] wrongRoot = (byte[])publicKey.Clone();
        wrongRoot[31] ^= 0x01;
        Check.True(!LeanSphincs.Verify(wrongRoot, message, signature), "changed PK.root");

        // One flipped bit in every part of the signature.
        List<(string, int)> places = [("R", 0), ("R end", 15), ("FORS secret 0", 16), ("FORS path 0", 32), ("FORS last", 16 + 4224 - 1)];
        for (int layer = 0; layer < 3; layer++)
        {
            int at = LeanSphincs.LayerOffset(layer), h = layer == 2 ? 10 : 8;
            places.Add(($"layer {layer} counter high", at));
            places.Add(($"layer {layer} counter low", at + 3));
            places.Add(($"layer {layer} chain 0", at + 4));
            places.Add(($"layer {layer} chain 63", at + 4 + 63 * 16 + 15));
            places.Add(($"layer {layer} path 0", at + 4 + 1024));
            places.Add(($"layer {layer} path top", at + 4 + 1024 + (h - 1) * 16 + 7));
        }
        places.Add(("last byte", LeanSphincs.SignatureSize - 1));
        foreach ((string what, int at) in places)
        {
            for (int bit = 0; bit < 8; bit += 7)
            {
                byte[] bad = (byte[])signature.Clone();
                bad[at] ^= (byte)(1 << bit);
                Check.True(!LeanSphincs.Verify(publicKey, message, bad), $"flipped bit {bit} of {what}");
            }
        }
        Random random = new(7);
        for (int i = 0; i < (TestOptions.Quick ? 50 : 400); i++)
        {
            byte[] bad = (byte[])signature.Clone();
            bad[random.Next(bad.Length)] ^= (byte)(1 << random.Next(8));
            Check.True(!LeanSphincs.Verify(publicKey, message, bad), "random flipped bit");
        }

        // Wrong lengths.
        Check.True(!LeanSphincs.Verify(publicKey, message, signature.AsSpan(0, signature.Length - 1)), "short signature");
        Check.True(!LeanSphincs.Verify(publicKey, message, [.. signature, 0]), "long signature");
        Check.True(!LeanSphincs.Verify(publicKey, message, []), "empty signature");
        Check.True(!LeanSphincs.Verify(publicKey.AsSpan(0, 31), message, signature), "short public key");
        Check.True(!LeanSphincs.Verify(publicKey, message.AsSpan(0, 31), signature), "short message");
        foreach (int length in new[] { 33, 36 })
        {
            byte[] suffix = new byte[length - 32];
            Check.True(!LeanSphincs.Verify([.. publicKey, .. suffix], message, signature), $"{length}-byte public key");
            Check.True(!LeanSphincs.Verify(publicKey, [.. message, .. suffix], signature), $"{length}-byte message");
        }
        Check.True(!LeanSphincsReference.Verify(publicKey, message, signature[..^1]), "short signature, reference");
        Check.Throws<ArgumentException>(() => key.Sign(new byte[31], new byte[LeanSphincs.SignatureSize]), "sign a short message");
        Check.Throws<ArgumentException>(() => key.Sign(new byte[33], new byte[LeanSphincs.SignatureSize]), "sign a long message");
        Check.Throws<ArgumentException>(() => key.Sign(message, new byte[LeanSphincs.SignatureSize - 1]), "short signature buffer");
        Check.Throws<ArgumentException>(() => LeanSphincsPrivateKey.FromSeed(new byte[31]), "short seed");
        Check.Throws<ArgumentException>(() => LeanSphincsPrivateKey.FromSeed(new byte[33]), "long seed");

        // A larger buffer gets the signature at its start and nothing after it.
        byte[] large = new byte[LeanSphincs.SignatureSize + 5];
        key.Sign(message, large);
        Check.Equal(signature, large.AsSpan(0, LeanSphincs.SignatureSize), "signature in a larger buffer");
        Check.Equal(new byte[5], large.AsSpan(LeanSphincs.SignatureSize), "nothing written after the signature");

        // No allocation per signature or verification on one thread.
        byte[] buffer = new byte[LeanSphincs.SignatureSize];
        byte[] first = Message(150), second = Message(151);
        key.Sign(first, buffer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        key.Sign(second, buffer);
        bool valid = LeanSphincs.Verify(publicKey, second, buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check.True(valid, "signature for the allocation test");
        Check.Equal(0L, allocated, "bytes allocated by signing and verification");

        // Concurrent signing with one key.
        byte[][] messages = Enumerable.Range(0, 4).Select(i => Message(200 + i)).ToArray();
        byte[][] signatures = new byte[4][];
        Parallel.For(0, 4, i => signatures[i] = Sign(key, messages[i]));
        for (int i = 0; i < 4; i++) Check.True(LeanSphincs.Verify(publicKey, messages[i], signatures[i]), "concurrent signing");

        // Disposal.
        LeanSphincsPrivateKey disposed = LeanSphincsPrivateKey.FromSeed(Seed(100));
        disposed.Dispose();
        disposed.Dispose();
        Check.Throws<ObjectDisposedException>(() => disposed.Sign(message, new byte[LeanSphincs.SignatureSize]), "sign after dispose");
        Check.Equal(publicKey, disposed.PublicKey, "public key after dispose");

        using LeanSphincsPrivateKey random1 = LeanSphincsPrivateKey.Generate();
        using LeanSphincsPrivateKey random2 = LeanSphincsPrivateKey.Generate();
        Check.True(!random1.PublicKey.SequenceEqual(random2.PublicKey), "random keys differ");
        Check.True(LeanSphincs.Verify(random1.PublicKey, message, Sign(random1, message)), "random key signs");
    }

    /// <summary>Byte-for-byte equality with the plain implementation, and each verifies the other's signatures.</summary>
    private static void AgreesWithReference()
    {
        int seeds = TestOptions.Quick ? 1 : 3, messages = TestOptions.Quick ? 1 : 2;
        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; i < seeds; i++)
        {
            byte[] seed = Seed(i);
            LeanSphincsReference.Permutations = 0;
            byte[] referenceKey = LeanSphincsReference.PublicKey(seed);
            Check.Equal(271_361L - 1, LeanSphincsReference.Permutations, "reference key generation: 271,361 less SK.prf, which it does not derive");
            using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
            Check.Equal(referenceKey, key.PublicKey, $"public key of seed {i}");
            for (int j = 0; j < messages; j++)
            {
                byte[] message = Message(10 * i + j);
                LeanSphincsReference.Permutations = 0;
                byte[] referenceSignature = LeanSphincsReference.Sign(seed, message);
                long trials = LeanSphincsReference.Counters(referenceSignature).Sum(c => (long)c + 1);
                Check.Equal(5 + 271_359 + 73_708 + 135_678 + 3 * (64 + 128) + trials, LeanSphincsReference.Permutations, "reference signing: the count of Section 6.4");
                byte[] signature = Sign(key, message);
                Check.Equal(referenceSignature, signature, $"signature of seed {i}, message {j}");
                Check.True(LeanSphincs.Verify(referenceKey, message, referenceSignature), "fast verifier accepts the reference signature");
                LeanSphincsReference.Permutations = 0;
                Check.True(LeanSphincsReference.Verify(key.PublicKey.ToArray(), message, signature), "reference verifier accepts the fast signature");
                Check.Equal(515L, LeanSphincsReference.Permutations, "reference verification: 515 permutations");
                byte[] bad = (byte[])signature.Clone();
                bad[LeanSphincs.LayerOffset(1) + 100] ^= 4;
                Check.True(!LeanSphincsReference.Verify(referenceKey, message, bad), "reference verifier rejects a changed signature");
                Check.True(!LeanSphincs.Verify(referenceKey, message, bad), "fast verifier rejects a changed signature");
            }
        }
        // An all-zero seed and an all-0xFF message, the edges of the byte encodings.
        if (!TestOptions.Quick)
        {
            byte[] seed = new byte[32], message = Enumerable.Repeat((byte)0xFF, 32).ToArray();
            using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
            Check.Equal(LeanSphincsReference.Sign(seed, message), Sign(key, message), "zero seed");
        }
        Console.WriteLine($"  reference agreement: {seeds} keys, {seeds * messages} signatures, {watch.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>The permutation counts of Section 6.4.</summary>
    private static void PermutationCounts()
    {
        byte[] seed = Seed(300), message = Message(300);
        CountingPermuter.Reset();
        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed<CountingPermuter>(seed, 1);
        Check.Equal(271_361L, CountingPermuter.Permutations, "key generation: 271,361 permutations");
        long keyCalls = CountingPermuter.Calls;

        CountingPermuter.Reset();
        byte[] signature = new byte[LeanSphincs.SignatureSize];
        key.Sign<CountingPermuter>(message, signature, 1);
        long trials = LeanSphincsReference.Counters(signature).Sum(c => (long)c + 1);
        // The specification: 5 + 271,359 (top tree) + 73,708 (FORS) + 135,678 (lower trees) + 3 (64 + 128) + trials.
        // The key keeps PK.seed, SK.prf and the top tree, which saves exactly the 271,361 of key generation.
        long specification = 5 + 271_359 + 73_708 + 135_678 + 3 * (64 + 128) + trials;
        Check.Equal(specification - 271_361, CountingPermuter.Permutations, "signing: the specification's count less key generation");
        (long signCalls, long signOneStateCalls) = (CountingPermuter.Calls, CountingPermuter.OneStateCalls);

        CountingPermuter.Reset();
        Check.True(LeanSphincsEngine<CountingPermuter>.Verify(key.PublicKey, message, signature), "counted verification");
        Check.Equal(515L, CountingPermuter.Permutations, "verification: 515 permutations");
        Check.Equal(54L, CountingPermuter.OneStateCalls, "verification: 54 one-state calls (T_k 4, T_v 3 x 8, Tree.fold 26)");
        long verifyCalls = CountingPermuter.Calls;
        Console.WriteLine($"  permutations: key generation 271,361 in {keyCalls:N0} eight-state calls; signing {specification - 271_361:N0} " +
                          $"(specification {specification:N0} with the top tree) in {signCalls:N0} eight-state and {signOneStateCalls} one-state calls; verification 515 in {verifyCalls} eight-state and {CountingPermuter.OneStateCalls} one-state calls");
    }

    /// <summary>The probability p of Section 7 and the average number of encoding attempts against 1/p.</summary>
    private static void GrindProbability()
    {
        // [y^128] (1 + y + y^2 + y^3)^64.
        BigInteger[] poly = [BigInteger.One];
        for (int i = 0; i < 64; i++)
        {
            BigInteger[] next = new BigInteger[poly.Length + 3];
            for (int j = 0; j < poly.Length; j++)
                for (int d = 0; d < 4; d++) next[j + d] += poly[j];
            poly = next;
        }
        Check.True(poly[128] == BigInteger.Parse("23195210617839120199658819909693679"), "the numerator of p in Section 7");
        double p = (double)poly[128] / Math.Pow(2, 128);
        Check.True(Math.Abs(1 / p - 14670.4) < 0.1, "1/p = 14,670.4 (Section 6.4)");
        Check.True(Math.Log2(p) >= -13.85, "p >= 2^-13.85");

        int samples = TestOptions.Quick ? 300 : 3000;
        Random random = new(11);
        double total = 0;
        for (int i = 0; i < samples; i++)
        {
            ulong pk0 = (ulong)random.NextInt64(), pk1 = (ulong)random.NextInt64(), m0 = (ulong)random.NextInt64(), m1 = (ulong)random.NextInt64();
            long c = LeanSphincsEngine<DefaultPermuter>.Grind(pk0, pk1, 0, (ulong)i, (uint)(i & 255), m0, m1, 0, 1UL << 32, out _, out _);
            total += c + 1;
        }
        double mean = total / samples, sigma = 1 / p * Math.Sqrt(1 - p) / Math.Sqrt(samples);
        Console.WriteLine($"  counter search: {mean:F0} attempts on average over {samples} searches; 1/p = {1 / p:F1}, standard error {sigma:F0}");
        Check.True(Math.Abs(mean - 1 / p) < 5 * sigma, "average attempts within five standard errors of 1/p");
    }

    /// <summary>The scalar, AVX2, AVX-512 and Neon paths of the engine give the same keys and signatures.</summary>
    private static void EnginePaths()
    {
        byte[] seed = Seed(400), message = Message(400);
        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
        byte[] expected = Sign(key, message);
        Check.True(LeanSphincsEngine<ScalarPermuter>.Verify(key.PublicKey, message, expected), "scalar verification");
        if (!TestOptions.Quick)
        {
            using LeanSphincsPrivateKey scalar = LeanSphincsPrivateKey.FromSeed<ScalarPermuter>(seed, 1);
            Check.Equal(key.PublicKey, scalar.PublicKey, "scalar path, public key");
            byte[] signature = new byte[LeanSphincs.SignatureSize];
            scalar.Sign<ScalarPermuter>(message, signature, 1);
            Check.Equal(expected, signature, "scalar path, signature");
        }
        if (Avx2Permuter.IsSupported)
        {
            using LeanSphincsPrivateKey avx2 = LeanSphincsPrivateKey.FromSeed<Avx2Permuter>(seed, 1);
            Check.Equal(key.PublicKey, avx2.PublicKey, "AVX2 path, public key");
            byte[] signature = new byte[LeanSphincs.SignatureSize];
            avx2.Sign<Avx2Permuter>(message, signature, 1);
            Check.Equal(expected, signature, "AVX2 path, signature");
            Check.True(LeanSphincsEngine<Avx2Permuter>.Verify(key.PublicKey, message, expected), "AVX2 verification");
        }
        else Console.WriteLine("  AVX2 not supported: its path is not tested");
        if (Avx512Permuter.IsSupported)
        {
            using LeanSphincsPrivateKey avx512 = LeanSphincsPrivateKey.FromSeed<Avx512Permuter>(seed, 1);
            Check.Equal(key.PublicKey, avx512.PublicKey, "AVX-512 path, public key");
            byte[] signature = new byte[LeanSphincs.SignatureSize];
            avx512.Sign<Avx512Permuter>(message, signature, 1);
            Check.Equal(expected, signature, "AVX-512 path, signature");
            Check.True(LeanSphincsEngine<Avx512Permuter>.Verify(key.PublicKey, message, expected), "AVX-512 verification");
        }
        else Console.WriteLine("  AVX-512 not supported: its path is not tested");
        if (NeonPermuter.IsSupported)
        {
            using LeanSphincsPrivateKey neon = LeanSphincsPrivateKey.FromSeed<NeonPermuter>(seed, 1);
            Check.Equal(key.PublicKey, neon.PublicKey, "Neon path, public key");
            byte[] signature = new byte[LeanSphincs.SignatureSize];
            neon.Sign<NeonPermuter>(message, signature, 1);
            Check.Equal(expected, signature, "Neon path, signature");
            Check.True(LeanSphincsEngine<NeonPermuter>.Verify(key.PublicKey, message, expected), "Neon verification");
        }
        else Console.WriteLine("  Arm64 not supported: the Neon path is not tested");
    }

    /// <summary>Keys and signatures do not depend on the number of threads.</summary>
    private static void Parallelism()
    {
        byte[] seed = Seed(500);
        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
        int[] threads = TestOptions.Quick ? [3] : [2, 3, 4, Environment.ProcessorCount, 64];
        for (int m = 0; m < (TestOptions.Quick ? 2 : 6); m++)
        {
            byte[] message = Message(500 + m);
            byte[] expected = Sign(key, message);
            foreach (int t in threads)
                Check.Equal(expected, Sign(key, message, t), $"signature with {t} threads");
        }
        foreach (int t in threads)
        {
            using LeanSphincsPrivateKey parallel = LeanSphincsPrivateKey.FromSeed(seed, t);
            Check.Equal(key.PublicKey, parallel.PublicKey, $"key generation with {t} threads");
        }
    }

    /// <summary>
    /// VerifyBatch against Verify, triple by triple: batches of several sizes mixing valid signatures, one changed
    /// byte in every part, wrong messages and wrong keys, the shared-message form, thread counts, engine paths.
    /// </summary>
    private static void BatchVerification()
    {
        const int pool = 23, keyCount = 6;
        LeanSphincsPrivateKey[] keys = Enumerable.Range(0, keyCount).Select(i => LeanSphincsPrivateKey.FromSeed(Seed(700 + i))).ToArray();
        try
        {
            byte[][] messages = Enumerable.Range(0, pool).Select(i => Message(700 + i)).ToArray();
            byte[][] signatures = Enumerable.Range(0, pool).Select(i => Sign(keys[i % keyCount], messages[i])).ToArray();
            byte[] shared = Message(799);
            byte[][] sharedSignatures = Enumerable.Range(0, pool).Select(i => Sign(keys[i % keyCount], shared)).ToArray();
            Random random = new(21);

            // One case: (public key, message, signature), changed in one of ten ways or left valid.
            (byte[] Key, byte[] Message, byte[] Signature) Case(int i, bool sharedMessage, int kind)
            {
                byte[] key = keys[i % keyCount].PublicKey.ToArray();
                byte[] message = sharedMessage ? shared : messages[i];
                byte[] signature = (byte[])(sharedMessage ? sharedSignatures[i] : signatures[i]).Clone();
                int layer = random.Next(3), at = LeanSphincs.LayerOffset(layer), h = layer == 2 ? 10 : 8;
                switch (kind)
                {
                    case 0: case 1: case 2: break;                                                     // valid
                    case 3: signature[random.Next(16)] ^= (byte)(1 << random.Next(8)); break;          // randomizer
                    case 4: signature[16 + random.Next(4224)] ^= (byte)(1 << random.Next(8)); break;   // FORS opening
                    case 5: signature[at + random.Next(4)] ^= (byte)(1 << random.Next(8)); break;      // a layer's counter
                    case 6: signature[at + 4 + random.Next(1024)] ^= (byte)(1 << random.Next(8)); break; // a chain value
                    case 7: signature[at + 4 + 1024 + random.Next(16 * h)] ^= (byte)(1 << random.Next(8)); break; // a path
                    case 8: if (!sharedMessage) { message = (byte[])message.Clone(); message[random.Next(32)] ^= 1; } else key = keys[(i + 1) % keyCount].PublicKey.ToArray(); break;
                    default: key = keys[(i + 1) % keyCount].PublicKey.ToArray(); break;               // wrong key
                }
                return (key, message, signature);
            }

            int checkedBatches = 0, validCount = 0, invalidCount = 0;
            foreach (int size in new[] { 1, 2, 7, 8, 9, 16, 23 })
            {
                foreach (bool sharedMessage in new[] { false, true })
                {
                    for (int round = 0; round < (TestOptions.Quick ? 1 : 3); round++)
                    {
                        var cases = Enumerable.Range(0, size).Select(i => Case((i + 5 * round) % pool, sharedMessage, random.Next(10))).ToArray();
                        if (round == 0 && size == 8) cases[3] = Case(3, sharedMessage, 0); // at least one valid among invalid neighbours
                        byte[] allKeys = cases.SelectMany(c => c.Key).ToArray();
                        byte[] allMessages = sharedMessage && size != 1 ? shared : cases.SelectMany(c => c.Message).ToArray();
                        byte[] allSignatures = cases.SelectMany(c => c.Signature).ToArray();
                        bool[] expected = cases.Select(c => LeanSphincs.Verify(c.Key, c.Message, c.Signature)).ToArray();
                        validCount += expected.Count(e => e);
                        invalidCount += expected.Count(e => !e);
                        foreach (int threads in new[] { 1, 3, 0 })
                        {
                            bool[] results = new bool[size];
                            LeanSphincs.VerifyBatch(allKeys, allMessages, allSignatures, results, threads);
                            for (int k = 0; k < size; k++)
                                Check.Equal(expected[k], results[k], $"batch of {size}, shared {sharedMessage}, {threads} threads, signature {k}");
                        }
                        checkedBatches++;
                    }
                }
            }

            // All valid: every result true, and 515 permutations per signature in 515 calls per group of eight.
            byte[] keys16 = Enumerable.Range(0, 16).SelectMany(i => keys[i % keyCount].PublicKey.ToArray()).ToArray();
            byte[] messages16 = messages[..16].SelectMany(m => m).ToArray();
            byte[] signatures16 = signatures[..16].SelectMany(s => s).ToArray();
            foreach (int size in new[] { 8, 9, 16 })
            {
                bool[] results = new bool[size];
                CountingPermuter.Reset();
                LeanSphincs.VerifyBatch<CountingPermuter>(keys16[..(32 * size)], messages16[..(32 * size)], signatures16[..(LeanSphincs.SignatureSize * size)], results, 1);
                Check.True(results.All(r => r), $"all {size} valid");
                Check.Equal(515L * size, CountingPermuter.Permutations, $"permutations of a batch of {size}");
                Check.Equal(515L * ((size + 7) / 8), CountingPermuter.Calls, $"eight-state calls of a batch of {size}");
            }

            // The engine paths give the same results on a mixed batch.
            {
                var cases = Enumerable.Range(0, 8).Select(i => Case(i, false, i + 2)).ToArray();
                byte[] allKeys = cases.SelectMany(c => c.Key).ToArray(), allMessages = cases.SelectMany(c => c.Message).ToArray(), allSignatures = cases.SelectMany(c => c.Signature).ToArray();
                bool[] expected = cases.Select(c => LeanSphincs.Verify(c.Key, c.Message, c.Signature)).ToArray();
                bool[] results = new bool[8];
                LeanSphincs.VerifyBatch<ScalarPermuter>(allKeys, allMessages, allSignatures, results, 1);
                Check.True(results.SequenceEqual(expected), "batch, scalar path");
                if (Avx2Permuter.IsSupported)
                {
                    LeanSphincs.VerifyBatch<Avx2Permuter>(allKeys, allMessages, allSignatures, results, 1);
                    Check.True(results.SequenceEqual(expected), "batch, AVX2 path");
                }
                if (Avx512Permuter.IsSupported)
                {
                    LeanSphincs.VerifyBatch<Avx512Permuter>(allKeys, allMessages, allSignatures, results, 1);
                    Check.True(results.SequenceEqual(expected), "batch, AVX-512 path");
                }
                if (NeonPermuter.IsSupported)
                {
                    LeanSphincs.VerifyBatch<NeonPermuter>(allKeys, allMessages, allSignatures, results, 1);
                    Check.True(results.SequenceEqual(expected), "batch, Neon path");
                }
            }

            // Lengths that do not fit.
            byte[] twoKeys = keys16[..64], twoMessages = messages16[..64], twoSignatures = signatures16[..(2 * LeanSphincs.SignatureSize)];
            Check.Throws<ArgumentException>(() => LeanSphincs.VerifyBatch(twoKeys[..63], twoMessages, twoSignatures, new bool[2]), "short keys");
            Check.Throws<ArgumentException>(() => LeanSphincs.VerifyBatch(twoKeys, twoMessages, twoSignatures[..^1], new bool[2]), "short signatures");
            Check.Throws<ArgumentException>(() => LeanSphincs.VerifyBatch(twoKeys, twoMessages[..40], twoSignatures, new bool[2]), "messages neither one nor one each");
            Check.Throws<ArgumentException>(() => LeanSphincs.VerifyBatch(twoKeys, twoMessages, twoSignatures, new bool[3]), "more results than signatures");
            bool[] none = [];
            LeanSphincs.VerifyBatch([], [], [], none);
            Check.True(true, "empty batch");
            Check.True(validCount > 0 && invalidCount > 0, "the mixed batches hold valid and invalid signatures");
            Console.WriteLine($"  batch verification: {checkedBatches} mixed batches ({validCount} valid, {invalidCount} invalid signatures), each against Verify with 1, 3 and all threads");
        }
        finally
        {
            foreach (LeanSphincsPrivateKey key in keys) key.Dispose();
        }
    }
}
