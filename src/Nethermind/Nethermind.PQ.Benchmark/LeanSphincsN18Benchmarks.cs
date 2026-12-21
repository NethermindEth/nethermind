using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>leanSPHINCS of ethereum/lean-sphincs (<see cref="LeanSphincsN18"/>), standard profile.</summary>
internal static class LeanSphincsN18Benchmarks
{
    internal static void Run()
    {
        byte[] seed = Enumerable.Range(0x80, 32).Select(i => (byte)i).ToArray();
        byte[][] messages = Enumerable.Range(0, 64).Select(i => Enumerable.Repeat((byte)i, LeanSphincsN18.MessageSize).ToArray()).ToArray();
        int all = Environment.ProcessorCount;
        using LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(seed);
        byte[] publicKey = key.PublicKey.ToArray();
        byte[][] signatures = new byte[messages.Length][];
        byte[] scratch = new byte[LeanSphincsN18.SignatureSize];

        void Verify(int i)
        {
            if (!LeanSphincsN18.Verify(publicKey, messages[i], signatures[i]))
                throw new InvalidOperationException($"Signature for message {i} does not verify.");
        }

        for (int i = 0; i < messages.Length; i++)
        {
            signatures[i] = new byte[LeanSphincsN18.SignatureSize];
            key.Sign(messages[i], signatures[i]);
            key.Sign(messages[i], scratch, all);
            if (!scratch.AsSpan().SequenceEqual(signatures[i]))
                throw new InvalidOperationException($"Thread counts produced different signatures for message {i}.");
            Verify(i);
        }
        int nextSign = 0, nextSignAll = 0, nextVerify = 0;

        Bench.Header("leanSPHINCS n18 (ethereum/lean-sphincs), standard profile: microseconds per call", "one thread", $"{all} threads");
        Bench.Row("key generation",
            () => LeanSphincsN18PrivateKey.FromSeed(seed).Dispose(),
            () => LeanSphincsN18PrivateKey.FromSeed(seed, LeanSphincsN18Profile.Standard, all).Dispose());
        Bench.MeanRow($"signing (mean of {messages.Length})", messages.Length,
            () => key.Sign(messages[nextSign++ % messages.Length], scratch),
            () => key.Sign(messages[nextSignAll++ % messages.Length], scratch, all));
        Bench.Row("verification", () => Verify(nextVerify++ % messages.Length), null);
    }
}
