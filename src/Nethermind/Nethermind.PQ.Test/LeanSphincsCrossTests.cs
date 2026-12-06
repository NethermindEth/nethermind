using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// leanSPHINCS against LeanSphincsIndependent.cs, a reference that was written from the text of the specification
/// by someone who saw neither the library's code nor its own tests, with the Keccak of BouncyCastle.
/// </summary>
internal static class LeanSphincsCrossTests
{
    internal static void Run()
    {
        byte[] signature = new byte[LeanSphincs.SignatureSize];
        // Three complete keys and signatures that the independent reference produced on its own.
        for (int n = 1; n <= 3; n++)
        {
            Dictionary<string, string> vector = Check.DataFields($"LeanSphincsVector{n}.txt");
            byte[] seed = Check.FromHex(vector["skseed"]), message = Check.FromHex(vector["message"]);
            byte[] expectedKey = Check.FromHex(vector["publickey"]), expectedSignature = Check.FromHex(vector["signature"]);
            using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
            Check.Equal(expectedKey, key.PublicKey, $"public key of independent vector {n}");
            key.Sign(message, signature);
            Check.Equal(expectedSignature, signature, $"signature of independent vector {n}");
            Check.True(LeanSphincs.Verify(expectedKey, message, expectedSignature), $"independent vector {n} verifies");
        }

        // Three keys and signatures of the Rust reference implementation (leanVM, crates/lean_sphincs at commit
        // 324c10bd), written by benchmarks/native/leansphincs_bench.rs.
        for (int n = 1; n <= 3; n++)
        {
            Dictionary<string, string> vector = Check.DataFields($"LeanSphincsRustVector{n}.txt");
            byte[] seed = Check.FromHex(vector["skseed"]), message = Check.FromHex(vector["message"]);
            byte[] expectedKey = Check.FromHex(vector["publickey"]), expectedSignature = Check.FromHex(vector["signature"]);
            using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
            Check.Equal(expectedKey, key.PublicKey, $"public key of Rust vector {n}");
            key.Sign(message, signature);
            Check.Equal(expectedSignature, signature, $"signature of Rust vector {n}");
            Check.True(LeanSphincs.Verify(expectedKey, message, expectedSignature), $"Rust vector {n} verifies");
            Check.True(LeanSphincsIndependent.Verify(expectedKey, message, expectedSignature), $"the independent verifier accepts Rust vector {n}");
        }

        // Fresh keys and messages: each side accepts the other's signatures and rejects the same changed ones.
        int rounds = TestOptions.Quick ? 2 : 6;
        for (int n = 0; n < rounds; n++)
        {
            byte[] seed = Check.Bytes($"leanSPHINCS cross seed {n}", 32), message = Check.Bytes($"leanSPHINCS cross message {n}", 32);
            using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
            LeanSphincsIndependent.KeyGen(seed, out byte[] independentKey);
            Check.Equal(independentKey, key.PublicKey, $"public key {n}");
            key.Sign(message, signature, n % 2 == 0 ? 1 : 0);
            Check.Equal(LeanSphincsIndependent.Sign(seed, message), signature, $"signature {n}");
            Check.True(LeanSphincsIndependent.Verify(independentKey, message, signature), $"the independent verifier accepts signature {n}");
            Random random = new(n);
            for (int change = 0; change < 40; change++)
            {
                byte[] changed = (byte[])signature.Clone();
                changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
                bool fast = LeanSphincs.Verify(independentKey, message, changed), plain = LeanSphincsIndependent.Verify(independentKey, message, changed);
                Check.True(fast == plain, $"both verifiers agree on a changed signature ({n}, {change})");
                Check.True(!fast, "a changed signature fails");
            }
        }
    }
}
