using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Ethereum.LeanSig;

/// <summary>leanSig: Poseidon1, key generation, signing and verification for PROD_CONFIG.</summary>
internal static class LeanSigBenchmarks
{
    internal static void Run()
    {
        uint[] one16 = new uint[16], one24 = new uint[24], many16 = new uint[16 * 16], many24 = new uint[24 * 16];
        Random random = new(1);
        foreach (uint[] a in new[] { one16, one24, many16, many24 })
            for (int i = 0; i < a.Length; i++) a[i] = (uint)random.Next(0, 0x7F000000);

        Bench.Header("leanSig Poseidon1 over KoalaBear: microseconds per call", "this");
        Bench.Row("Poseidon1 width 16, one state, scalar", () => LeanSigPoseidon.Permute16(one16));
        Bench.Row("Poseidon1 width 24, one state, scalar", () => LeanSigPoseidon.Permute24Scalar(one24));
        if (LeanSigPoseidonSingle.IsSupported)
            Bench.Row("Poseidon1 width 24, one state, AVX-512 inside the state", () => LeanSigPoseidonSingle.Permute24(one24));
        foreach ((int level, string name) in new[] { (2, "AVX-512"), (1, "AVX2"), (0, "no vectors") })
        {
            if (level == 2 && !Avx512F.IsSupported || level == 1 && !Avx2.IsSupported) continue;
            Bench.Row($"Poseidon1 width 16, sixteen states, {name}", () => LeanSigPoseidon.PermuteX16(many16, PoseidonTables.Width16, level));
            Bench.Row($"Poseidon1 width 24, sixteen states, {name}", () => LeanSigPoseidon.PermuteX16(many24, PoseidonTables.Width24, level));
        }

        LeanSigParameters prod = LeanSigParameters.Prod;
        LeanSigHasher hasher = new(prod, [1, 2, 3, 4, 5]);
        byte[] prfKey = new byte[32];
        random.NextBytes(prfKey);
        uint[] leaves = new uint[8 * 1024], parents = new uint[8 * 512];
        int threads = Environment.ProcessorCount;

        // A PROD key for signing and verification (the smallest: two bottom trees).
        // Deterministic, so that the number of signing attempts is the same from run to run.
        Random keyRandom = new(7);
        (LeanSigPublicKey pk, LeanSigSecretKey sk) = LeanSig.GenerateKey(prod, 0, 1, b => keyRandom.NextBytes(b), threads);
        byte[][] messages = Enumerable.Range(0, 64).Select(i => { byte[] m = new byte[32]; random.NextBytes(m); return m; }).ToArray();
        LeanSigSignature[] signatures = messages.Select((m, i) => LeanSig.Sign(sk, (ulong)(1000 + i), m)).ToArray();
        int signIndex = 0, verifyIndex = 0;

        Bench.Header("leanSig PROD_CONFIG: microseconds per call", "this");
        Bench.Row("key generation, 1,024 epochs (leaves and tree nodes), one thread", () =>
        {
            LeanSigScheme.ComputeLeaves(hasher, prfKey, 4096, 1024, leaves, 1);
            HashLevels(hasher, leaves, parents);
        });
        Bench.Row($"key generation, 1,024 epochs, {threads} threads", () =>
        {
            LeanSigScheme.ComputeLeaves(hasher, prfKey, 4096, 1024, leaves, threads);
            HashLevels(hasher, leaves, parents);
        });
        if (!BenchmarkOptions.Quick)
        {
            // The whole of the smallest key, which is what benchmarks/native/leansig_bench.rs times in the reference.
            Bench.Row("key generation of the smallest key (131,072 epochs), one thread",
                () => LeanSig.GenerateKey(prod, 0, 1 << 17, b => keyRandom.NextBytes(b), 1));
            Bench.Row($"key generation of the smallest key (131,072 epochs), {threads} threads",
                () => LeanSig.GenerateKey(prod, 0, 1 << 17, b => keyRandom.NextBytes(b), threads));
        }
        Bench.Row("sign (average over 64 messages)", () =>
        {
            int i = signIndex++ & 63;
            LeanSig.Sign(sk, (ulong)(1000 + i), messages[i]);
        });
        Bench.Row("verify (average over 64 signatures)", () =>
        {
            int i = verifyIndex++ & 63;
            if (!LeanSig.Verify(pk, (ulong)(1000 + i), messages[i], signatures[i])) throw new InvalidOperationException();
        });
        byte[] pkBytes = pk.ToBytes(), sigBytes = signatures[0].ToBytes();
        Bench.Row("verify from bytes", () => LeanSig.Verify(prod, pkBytes, 1000, messages[0], sigBytes));

        // Batch verification of 256 signatures (the 64 above, four times), per signature.
        const int batch = 256;
        byte[] batchKeys = Enumerable.Repeat(pkBytes, batch).SelectMany(b => b).ToArray();
        byte[] batchMessages = Enumerable.Range(0, batch).SelectMany(i => messages[i & 63]).ToArray();
        byte[] batchSignatures = Enumerable.Range(0, batch).SelectMany(i => signatures[i & 63].ToBytes()).ToArray();
        ulong[] batchEpochs = Enumerable.Range(0, batch).Select(i => (ulong)(1000 + (i & 63))).ToArray();
        bool[] batchResults = new bool[batch];
        foreach ((int t, string name) in new[] { (1, "one thread"), (threads, $"{threads} threads") })
        {
            string row = $"verify batch of {batch}, {name} (per signature)";
            if (!BenchmarkOptions.Matches(row)) continue;
            double us = Bench.Time(() =>
            {
                LeanSig.VerifyBatch(prod, batchKeys, batchEpochs, batchMessages, batchSignatures, batchResults, t);
                if (!batchResults.All(v => v)) throw new InvalidOperationException();
            });
            Console.WriteLine(row + "," + (us / batch).ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        }

        // The average number of signing attempts (one width-24 permutation and one SHAKE128 each).
        long attempts = 0;
        uint[] prefix = new uint[16], rho = new uint[8 * 7];
        byte[] digits = new byte[prod.Dimension];
        LeanSigHasher keyHasher = new(prod, sk.Parameter);
        for (int i = 0; i < 64; i++)
        {
            keyHasher.MessageHashPrefix(messages[i], (ulong)(1000 + i), prefix);
            for (int counter = 0; ; counter++)
            {
                LeanSigPrf.RandomnessX8(sk.PrfKey, (uint)(1000 + i), messages[i], (ulong)counter, 7, rho);
                if (keyHasher.Codeword(prefix, rho.AsSpan(0, 7), digits)) { attempts += counter + 1; break; }
            }
        }
        Console.WriteLine($"# signing attempts per signature, average over 64 messages: {attempts / 64.0:F0}");

        // The work of one batch of sixteen signing attempts, by part.
        Bench.Header("leanSig PROD_CONFIG signing: one batch of sixteen attempts, microseconds", "this");
        uint[] rhos = new uint[7 * 16], hashes = new uint[6 * 16];
        byte[] attemptDigits = new byte[prod.Dimension];
        keyHasher.MessageHashPrefix(messages[0], 1000, prefix);
        Bench.Row("randomness rho (two eight-way SHAKE128)", () =>
        {
            LeanSigPrf.RandomnessX8(sk.PrfKey, 1000, messages[0], 0, 7, rhos);
            LeanSigPrf.RandomnessX8(sk.PrfKey, 1000, messages[0], 8, 7, rhos.AsSpan(56));
        });
        Bench.Row("message hashes (sixteen width-24 permutations)", () => keyHasher.MessageHashX16(prefix, rhos, hashes));
        Bench.Row("decode and target-sum test, digit-sum shortcut", () => { for (int k = 0; k < 16; k++) keyHasher.Decode(hashes.AsSpan(6 * k, 6), attemptDigits); });
        Bench.Row("decode and target-sum test, as the specification writes it", () => { for (int k = 0; k < 16; k++) keyHasher.DecodeGeneral(hashes.AsSpan(6 * k, 6), attemptDigits); });
        sk.Dispose();
    }

    /// <summary>The node hashes above 1,024 leaves (1,023 width-24 compressions), as key generation does them.</summary>
    private static void HashLevels(LeanSigHasher hasher, uint[] leaves, uint[] parents)
    {
        int count = 1024;
        uint[] current = leaves;
        for (int level = 1; count > 1; level++)
        {
            count /= 2;
            for (int g = 0; g + 16 <= count; g += 16) hasher.NodesX16(level, (ulong)g, current.AsSpan(16 * g), parents.AsSpan(8 * g));
            uint[] l = new uint[8], r = new uint[8], p = new uint[8];
            for (int k = count / 16 * 16; k < count; k++)
            {
                current.AsSpan(16 * k, 8).CopyTo(l);
                current.AsSpan(16 * k + 8, 8).CopyTo(r);
                hasher.Node(level, (ulong)k, l, r, p);
                p.CopyTo(parents, 8 * k);
            }
            if (current == leaves) current = new uint[parents.Length];
            Array.Copy(parents, current, 8 * count);
        }
    }
}
