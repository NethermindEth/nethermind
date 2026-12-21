using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>leanSPHINCS of ethereum/lean-sphincs (<see cref="LeanSphincsN20"/>), standard profile.</summary>
internal static class LeanSphincsN20Benchmarks
{
    internal static void Run()
    {
        byte[] seed = Enumerable.Range(0x80, 32).Select(i => (byte)i).ToArray();
        byte[][] messages = Enumerable.Range(0, 64).Select(i => Enumerable.Repeat((byte)i, LeanSphincsN20.MessageSize).ToArray()).ToArray();
        int all = Environment.ProcessorCount;
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(seed);
        byte[] publicKey = key.PublicKey.ToArray();
        byte[][] signatures = new byte[messages.Length][];
        byte[] scratch = new byte[LeanSphincsN20.SignatureSize];

        void Verify(int i)
        {
            if (!LeanSphincsN20.Verify(publicKey, messages[i], signatures[i]))
                throw new InvalidOperationException($"Signature for message {i} does not verify.");
        }

        for (int i = 0; i < messages.Length; i++)
        {
            signatures[i] = new byte[LeanSphincsN20.SignatureSize];
            key.Sign(messages[i], signatures[i]);
            key.Sign(messages[i], scratch, all);
            if (!scratch.AsSpan().SequenceEqual(signatures[i]))
                throw new InvalidOperationException($"Thread counts produced different signatures for message {i}.");
            Verify(i);
        }
        byte[] batchKeys = Enumerable.Repeat(publicKey, messages.Length).SelectMany(k => k).ToArray();
        byte[] batchMessages = messages.SelectMany(m => m).ToArray(), batchSignatures = signatures.SelectMany(s => s).ToArray();
        bool[] results = new bool[messages.Length];
        void Batch(int threads)
        {
            LeanSphincsN20.VerifyBatch(batchKeys, batchMessages, batchSignatures, results, threads);
            if (results.Contains(false)) throw new InvalidOperationException("A batch signature failed.");
        }
        int nextSign = 0, nextSignAll = 0, nextVerify = 0, nextScalar = 0;

        Bench.Header("leanSPHINCS n20 (ethereum/lean-sphincs), standard profile: microseconds per call", "one thread", $"{all} threads");
        Bench.Row("key generation",
            () => LeanSphincsN20PrivateKey.FromSeed(seed).Dispose(),
            () => LeanSphincsN20PrivateKey.FromSeed(seed, LeanSphincsN20Profile.Standard, all).Dispose());
        Bench.MeanRow($"signing (mean of {messages.Length})", messages.Length,
            () => key.Sign(messages[nextSign++ % messages.Length], scratch),
            () => key.Sign(messages[nextSignAll++ % messages.Length], scratch, all));
        Bench.Row("scalar verification", () =>
        {
            int i = nextScalar++ % messages.Length;
            if (!LeanSphincsN20.VerifyScalar(publicKey, messages[i], signatures[i]))
                throw new InvalidOperationException($"Scalar verification failed for message {i}.");
        }, null);
        Bench.Row($"verification (batch of {messages.Length})", () => Batch(1), () => Batch(all));
        Bench.Row("verification", () => Verify(nextVerify++ % messages.Length), null);
    }
}
