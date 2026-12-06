using Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>leanXMSS: key generation, the first signature under a bottom tree, later signatures, verification.</summary>
internal static class LeanXmssBenchmarks
{
    internal static void Run()
    {
        // The seed and the messages of benchmarks/native/leanxmss_bench.rs, which times the Rust reference.
        ReferenceStream stream = new(2026);
        byte[] seed = stream.Bytes32(), signature = new byte[LeanXmss.SignatureSize];
        byte[][] messages = Enumerable.Range(0, 512).Select(_ => stream.Bytes32()).ToArray();
        byte[] message = messages[0];
        using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(seed, 0, 0);
        byte[] publicKey = key.PublicKey.ToArray();
        key.Prepare(0, 0);
        uint index = 0;
        int tree = 1;

        Bench.Header("leanXMSS: microseconds per call", "one thread", "all threads");
        Bench.Row("leanXMSS key generation (top tree, 13.9 million hashes)",
            () => LeanXmssPrivateKey.FromSeed(seed, 0, 1).Dispose(),
            () => LeanXmssPrivateKey.FromSeed(seed, 0, 0).Dispose());
        Bench.Row("leanXMSS new bottom tree and its top-layer signature",
            () => key.Prepare(tree++ & 0xFFFF, 1),
            () => key.Prepare(tree++ & 0xFFFF, 0));
        key.Prepare(0, 0);
        int calls = BenchmarkOptions.Quick ? 64 : 512;
        string signRow = $"leanXMSS sign, mean of {calls} (bottom tree ready; about a million hashes of search)";
        if (BenchmarkOptions.Matches(signRow))
        {
            double one = SignAll(seed, messages, calls, 1), many = SignAll(seed, messages, calls, 0);
            Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{signRow},{one:F3},{many:F3}"));
        }
        index = (uint)messages.Length;
        key.Sign(index++, message, signature, 0);
        if (!LeanXmss.Verify(publicKey, message, signature)) throw new InvalidOperationException("The benchmark signature does not verify.");
        Bench.Row("leanXMSS verify",
            () => LeanXmss.Verify(publicKey, message, signature),
            null);

        // Sixty-four signatures of one message by one key under different indices stand in for sixty-four signers.
        const int Many = 64;
        byte[] keys = new byte[32 * Many], signatures = new byte[LeanXmss.SignatureSize * Many];
        bool[] results = new bool[Many];
        for (int n = 0; n < Many; n++)
        {
            publicKey.CopyTo(keys, 32 * n);
            key.Sign(index++, message, signatures.AsSpan(LeanXmss.SignatureSize * n), 0);
        }
        LeanXmss.VerifyBatch(keys, message, signatures, results, 1);
        if (!results.All(r => r)) throw new InvalidOperationException("The benchmark signatures do not verify.");
        Bench.Row("leanXMSS verify 64 signatures at once (time for all 64)",
            () => LeanXmss.VerifyBatch(keys, message, signatures, results, 1),
            () => LeanXmss.VerifyBatch(keys, message, signatures, results, 0));
    }

    /// <summary>
    /// Signs message i with index i, as the reference's timing program does, and returns the mean time of a
    /// signature in microseconds. A key signs an index once, so the warm-up has a key of its own.
    /// </summary>
    private static double SignAll(byte[] seed, byte[][] messages, int calls, int threads)
    {
        byte[] signature = new byte[LeanXmss.SignatureSize];
        using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(seed, 0, 0);
        key.Prepare(0, 0);
        using (LeanXmssPrivateKey warm = LeanXmssPrivateKey.FromSeed(seed, 0, 0))
        {
            warm.Prepare(0, 0);
            for (uint i = 0; i < 3; i++) warm.Sign(i, messages[i], signature, threads);
            Thread.Sleep(250);
            warm.Sign(3, messages[3], signature, threads);
        }
        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < calls; i++) key.Sign((uint)i, messages[i], signature, threads);
        return System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMicroseconds / calls;
    }
}
