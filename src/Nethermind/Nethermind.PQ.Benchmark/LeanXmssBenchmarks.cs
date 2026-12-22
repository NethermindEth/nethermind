using Nethermind.PQ.Ethereum.LeanXmss;

internal static class LeanXmssBenchmarks
{
    internal static void Run()
    {
        const int b = 10, leaves = 1 << b, many = 64;
        Random random = new(2026);
        byte[] seed = new byte[LeanXmss.SeedSize], signature = new byte[LeanXmss.SignatureSize];
        random.NextBytes(seed);
        byte[][] messages = new byte[leaves][];
        for (int i = 0; i < leaves; i++)
        {
            messages[i] = new byte[LeanXmss.MessageSize];
            random.NextBytes(messages[i]);
        }

        LeanXmssPrivateKey NewKey(int threads) =>
            LeanXmssPrivateKey.FromSeed(b, seed, maxDegreeOfParallelism: threads);

        Bench.Header("leanXMSS: microseconds per call", "one thread", "all threads");
        Bench.Row("leanXMSS key generation (1024 leaves)", () => NewKey(1).Dispose(), () => NewKey(0).Dispose());
        using LeanXmssPrivateKey key = NewKey(0);
        uint index = 0;
        int calls = BenchmarkOptions.Quick ? 64 : 512;
        Bench.MeanRow($"leanXMSS sign (mean of {calls})", calls,
            () => { key.Sign(index, messages[index], signature); index++; }, null);

        index = 768;
        byte[] message = messages[index];
        byte[] publicKey = key.PublicKey.ToArray();
        key.Sign(index++, message, signature);
        if (!LeanXmss.Verify(publicKey, message, signature)) throw new InvalidOperationException("The benchmark signature does not verify.");
        Bench.Row("leanXMSS verify", () => LeanXmss.Verify(publicKey, message, signature), null);

        byte[] keys = new byte[LeanXmss.PublicKeySize * many], signatures = new byte[LeanXmss.SignatureSize * many];
        bool[] results = new bool[many];
        for (int n = 0; n < many; n++)
        {
            publicKey.CopyTo(keys, LeanXmss.PublicKeySize * n);
            key.Sign(index++, message, signatures.AsSpan(LeanXmss.SignatureSize * n));
        }
        LeanXmss.VerifyBatch(keys, message, signatures, results);
        if (!results.All(r => r)) throw new InvalidOperationException("The benchmark signatures do not verify.");
        Bench.Row("leanXMSS verify 64 signatures at once (time for all 64)",
            () => LeanXmss.VerifyBatch(keys, message, signatures, results),
            () => LeanXmss.VerifyBatch(keys, message, signatures, results, 0));
    }
}
