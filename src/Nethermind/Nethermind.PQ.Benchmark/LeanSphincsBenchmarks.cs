using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// leanSPHINCS against the plain second implementation of the tests (<c>LeanSphincsReference</c>: byte arrays,
/// BouncyCastle's Keccak-256, one hash at a time), the only other implementation there is.
/// </summary>
internal static class LeanSphincsBenchmarks
{
    internal static void Run()
    {
        // The seed and the 64 messages of benchmarks/native/leansphincs_bench.rs, which times the Rust reference.
        ReferenceStream stream = new(2026);
        byte[] seed = stream.Bytes32();
        byte[][] messages = Enumerable.Range(0, 64).Select(_ => stream.Bytes32()).ToArray();
        int all = Environment.ProcessorCount;
        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
        byte[] publicKey = key.PublicKey.ToArray();
        byte[][] signatures = messages.Select(m => { byte[] s = new byte[LeanSphincs.SignatureSize]; key.Sign(m, s); return s; }).ToArray();
        byte[] scratch = new byte[LeanSphincs.SignatureSize];
        int nextReference = 0, nextVerify = 0, nextVerifyReference = 0;

        Bench.Header("leanSPHINCS: microseconds per call (signing: mean over 64 messages)",
            "this, one thread", $"this, {all} threads", "plain scalar (simple reference)");
        Bench.Row("key generation",
            () => LeanSphincsPrivateKey.FromSeed(seed).Dispose(),
            () => LeanSphincsPrivateKey.FromSeed(seed, all).Dispose(),
            () => LeanSphincsReference.PublicKey(seed));
        if (BenchmarkOptions.Matches("signing"))
        {
            // The counter search makes the time depend on the message: this library signs all 64 per timed call.
            // The plain implementation spends under a tenth of its time there, so it takes one message per call.
            double one = Bench.Time(() => { foreach (byte[] m in messages) key.Sign(m, scratch); }) / messages.Length;
            double many = Bench.Time(() => { foreach (byte[] m in messages) key.Sign(m, scratch, all); }) / messages.Length;
            double plain = Bench.Time(() => LeanSphincsReference.Sign(seed, messages[nextReference++ & 63]));
            Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"signing,{one:F3},{many:F3},{plain:F3}"));
        }
        Bench.Row("verification",
            () => LeanSphincs.Verify(publicKey, messages[nextVerify & 63], signatures[nextVerify++ & 63]),
            null,
            () => LeanSphincsReference.Verify(publicKey, messages[nextVerifyReference & 63], signatures[nextVerifyReference++ & 63]));
        if (BenchmarkOptions.Matches("verify, 64 at once"))
        {
            // 64 signatures under 8 keys, verified by one VerifyBatch call; microseconds per signature.
            const int batch = 64;
            LeanSphincsPrivateKey[] batchKeys = Enumerable.Range(0, 8).Select(i => LeanSphincsPrivateKey.FromSeed(Enumerable.Repeat((byte)(i + 1), 32).ToArray(), all)).ToArray();
            byte[] batchPublicKeys = new byte[batch * LeanSphincs.PublicKeySize], batchMessages = new byte[batch * LeanSphincs.MessageSize];
            byte[] batchSignatures = new byte[batch * LeanSphincs.SignatureSize];
            new Random(3).NextBytes(batchMessages);
            for (int i = 0; i < batch; i++)
            {
                batchKeys[i % 8].PublicKey.CopyTo(batchPublicKeys.AsSpan(i * LeanSphincs.PublicKeySize));
                batchKeys[i % 8].Sign(batchMessages.AsSpan(i * LeanSphincs.MessageSize, LeanSphincs.MessageSize), batchSignatures.AsSpan(i * LeanSphincs.SignatureSize, LeanSphincs.SignatureSize), all);
            }
            foreach (LeanSphincsPrivateKey batchKey in batchKeys) batchKey.Dispose();
            bool[] results = new bool[batch];
            int nextSingle = 0;
            double single = Bench.Time(() => { int i = nextSingle++ & (batch - 1); LeanSphincs.Verify(batchPublicKeys.AsSpan(32 * i, 32), batchMessages.AsSpan(32 * i, 32), batchSignatures.AsSpan(LeanSphincs.SignatureSize * i, LeanSphincs.SignatureSize)); });
            double one = Bench.Time(() => LeanSphincs.VerifyBatch(batchPublicKeys, batchMessages, batchSignatures, results)) / batch;
            if (!results.All(r => r)) throw new InvalidOperationException("A batch signature did not verify.");
            double many = Bench.Time(() => LeanSphincs.VerifyBatch(batchPublicKeys, batchMessages, batchSignatures, results, all)) / batch;
            ulong[] bare = new ulong[200];
            double floor = Bench.Time(() => { for (int i = 0; i < 515; i++) Nethermind.PQ.Hashing.KeccakF1600.PermuteX8(ref bare[0]); }) / 8;
            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
            Console.WriteLine(string.Create(invariant, $"engine floor: 515 eight-state permutations / 8,{floor:F3},NaN,NaN"));
            Console.WriteLine(string.Create(invariant, $"verify single (same 64 signatures),{single:F3},NaN,NaN"));
            Console.WriteLine(string.Create(invariant, $"verify, 64 at once (per signature),{one:F3},{many:F3},NaN"));
        }

        // Permutations per operation, counted in this library (one per state that holds real work), with the calls
        // of the eight-state permutation; the plain implementation counts floor(r / 136) + 1 per hash of r bytes.
        CountingPermuter.Reset();
        LeanSphincsPrivateKey.FromSeed<CountingPermuter>(seed, 1).Dispose();
        (long keyPermutations, long keyCalls) = (CountingPermuter.Permutations, CountingPermuter.Calls);
        CountingPermuter.Reset();
        foreach (byte[] message in messages) key.Sign<CountingPermuter>(message, scratch, 1);
        (double signPermutations, double signCalls) = ((double)CountingPermuter.Permutations / messages.Length, (double)CountingPermuter.Calls / messages.Length);
        CountingPermuter.Reset();
        LeanSphincsEngine<CountingPermuter>.Verify(publicKey, messages[0], signatures[0]);
        (long verifyPermutations, long verifyCalls) = (CountingPermuter.Permutations, CountingPermuter.Calls);
        LeanSphincsReference.Permutations = 0;
        LeanSphincsReference.PublicKey(seed);
        long plainKey = LeanSphincsReference.Permutations;
        LeanSphincsReference.Permutations = 0;
        int plainMessages = BenchmarkOptions.Quick ? 2 : messages.Length;
        for (int i = 0; i < plainMessages; i++) LeanSphincsReference.Sign(seed, messages[i]);
        double plainSign = (double)LeanSphincsReference.Permutations / plainMessages;
        LeanSphincsReference.Permutations = 0;
        LeanSphincsReference.Verify(publicKey, messages[0], signatures[0]);
        long plainVerify = LeanSphincsReference.Permutations;

        Console.WriteLine();
        Console.WriteLine("## leanSPHINCS: Keccak-f[1600] permutations per call (this: permutations / eight-state calls; signing: mean over the messages)");
        Console.WriteLine("operation,this,plain scalar (simple reference)");
        Console.WriteLine($"key generation,{keyPermutations} / {keyCalls},{plainKey}");
        Console.WriteLine($"signing,{signPermutations:F0} / {signCalls:F0},{plainSign:F0}");
        Console.WriteLine($"verification,{verifyPermutations} / {verifyCalls},{plainVerify}");
    }
}
