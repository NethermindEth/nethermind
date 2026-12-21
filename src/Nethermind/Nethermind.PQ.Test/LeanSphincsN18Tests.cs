using System.Security.Cryptography;
using Nethermind.PQ.Ethereum.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN18Core;

/// <summary>
/// leanSPHINCS of ethereum/lean-sphincs (<see cref="LeanSphincsN18"/>): the known answers of its Lean specification
/// (formal/Tests/Spec.lean), its Python and Solidity vectors, parts of key generation and signing, rejections and both
/// profiles. The vectors are in Data/LeanSphincsN18Vectors.txt, written by scripts/extract-lean-sphincs-vectors.py.
/// </summary>
internal static class LeanSphincsN18Tests
{
    private static readonly Dictionary<string, string> Vectors = Check.DataFields("LeanSphincsN18Vectors.txt");

    private static byte[] Vector(string name) => Check.FromHex(Vectors[name]);

    /// <summary>The bytes <c>first, first + 1, …</c>.</summary>
    private static byte[] Ramp(int length, int first) => Enumerable.Range(0, length).Select(i => (byte)(first + i)).ToArray();

    private static readonly byte[] Seed = Ramp(32, 0x80);
    private static readonly byte[] Message = Ramp(36, 0xa0);

    // First 18 bytes of the SHAKE256 output in evm/sphincs.py keygen for seed 80 … 9f and b = 18.
    private static readonly byte[] AutomatedP = Check.FromHex("9c99d534eebe14f9440fb164ff8dd2d28bca");

    internal static void Run()
    {
        Sizes();
        Digest();
        KeyGenerationParts();
        SpecVectors();
        PythonVector();
        SolidityCases();
        Rejections();
        Failures();
        Parallelism();
        if (!TestOptions.Quick) AutomatedProfile();
    }

    private static byte[] Sign(LeanSphincsN18PrivateKey key, byte[] message, int threads = 1)
    {
        byte[] signature = new byte[LeanSphincsN18.SignatureSize];
        key.Sign(message, signature, threads);
        return signature;
    }

    private static void Sizes()
    {
        Check.Equal(36, LeanSphincsN18.PublicKeySize, "public key size");
        Check.Equal(36, LeanSphincsN18.MessageSize, "message size");
        Check.Equal(5646, LeanSphincsN18.SignatureSize, "signature size (SIG)");
        Check.Equal(40, Context.Length, "context length");
        // R (18), FORS (16 * 11 * 18 = 3,168), then per layer the counter, 36 chain values and the path (5, 5, 18).
        Check.Equal(3186, LayerOffset(0), "layer 0 offset");
        Check.Equal(3186 + 652 + 5 * 18, LayerOffset(1), "layer 1 offset");
        Check.Equal(3186 + 2 * (652 + 5 * 18), LayerOffset(2), "layer 2 offset");
        Check.Equal(LeanSphincsN18.SignatureSize, LayerOffset(2) + 652 + 18 * 18, "layer 2 ends the signature");
        Check.Equal(340_000L, LeanSphincsN18.SignatureLimit(LeanSphincsN18Profile.Standard), "standard limit");
        Check.Equal(32_610_000L, LeanSphincsN18.SignatureLimit(LeanSphincsN18Profile.Automated), "automated limit");
    }

    /// <summary>The address layout, the split of a digest and the positions of an index, against direct definitions.</summary>
    private static void Digest()
    {
        byte[] address = new byte[AddressSize];
        WriteAddress(address, 2, 0x0102030405060708, 9, 0x0a0b0c0d, 0x0e0f1011, 0x12131415);
        Check.Equal(Check.FromHex("02" + "0102030405060708" + "09" + "0a0b0c0d" + "0e0f1011" + "12131415"), address, "address layout");

        Random random = new(18);
        byte[] hash = new byte[32];
        int[] indices = new int[K];
        for (int round = 0; round < 1002; round++)
        {
            if (round < 2) hash.AsSpan().Fill(round == 0 ? (byte)0x00 : (byte)0xFF);
            else random.NextBytes(hash);
            uint index = SplitDigest(hash, indices);
            System.Numerics.BigInteger bits = new(hash.AsSpan(0, 20), isUnsigned: true, isBigEndian: true);
            for (int c = 0; c < K; c++)
                Check.Equal((int)((bits >> (160 - A * (c + 1))) & 1023), indices[c], "FORS index");
            uint expected = (uint)(((hash[20] << 16 | hash[21] << 8 | hash[22]) % (1 << 23)) << 5 | hash[23] % 32);
            Check.Equal(expected, index, "hypertree index");
            int[] heights = [5, 5, 18];
            for (int layer = 0; layer < 3; layer++)
            {
                uint e = index >> heights.Take(layer).Sum();
                Position(index, layer, out ulong tree, out uint leaf);
                Check.Equal((ulong)(e >> heights[layer]), tree, "tree");
                Check.Equal(e % (1u << heights[layer]), leaf, "leaf");
            }
        }
    }

    /// <summary>The parts of key generation that the specification's tests state for the seed 80 … 9f.</summary>
    private static void KeyGenerationParts()
    {
        byte[] p = new byte[N], prf = new byte[32];
        LeanSphincsN18Signer.DeriveKeys(Seed, 10, p, prf);
        Check.Equal(Vector("P"), p, "P");
        Check.Equal(Vector("prf"), prf, "SK.prf");

        byte[] leaves = new byte[8 * N];
        LeanSphincsN18Signer.WotsLeavesX8(p, Seed, 2, 0, 0, leaves);
        Check.Equal(Vector("wotsPk0"), leaves.AsSpan(0, N), "wotsPk of top leaf 0");
        LeanSphincsN18Signer.WotsLeavesX8(p, Seed, 2, 0, 1016, leaves);
        Check.Equal(Vector("wotsPk1023"), leaves.AsSpan(7 * N, N), "wotsPk of top leaf 1023");

        byte[] surrogates = new byte[8 * N];
        LeanSphincsN18Signer.Secrets(p, Seed, 2, 0, Surrogate, 0, 0, surrogates);
        Check.Equal(Vector("surrogates"), surrogates, "surrogates");

        LeanSphincsN18Signer.DeriveKeys(Seed, 18, p, prf);
        Check.Equal(AutomatedP, p, "automated profile derivation");
    }

    /// <summary>The key and signature of the specification's tests, the randomizer, and the high-leaf signature.</summary>
    private static void SpecVectors()
    {
        using LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(Seed, LeanSphincsN18Profile.Standard, maxDegreeOfParallelism: 0);
        Check.Equal(Vector("publicKey"), key.PublicKey, "public key of the seed 80 … 9f");
        byte[] signature = Sign(key, Message);
        Check.Equal(Vector("signature"), signature, "signature of the message a0 … c3");
        Check.Equal(Vector("R"), signature.AsSpan(0, N), "randomizer");
        Check.True(LeanSphincsN18.Verify(key.PublicKey, Message, signature), "the signature verifies");

        byte[] overlapping = new byte[LeanSphincsN18.SignatureSize];
        foreach (int offset in new[] { 0, N - 1, N })
        {
            Message.CopyTo(overlapping, offset);
            key.Sign(overlapping.AsSpan(offset, Message.Length), overlapping);
            Check.Equal(signature, overlapping, $"message at offset {offset} in the signature buffer");
        }

        Check.True(LeanSphincsN18.Verify(Vector("highPublicKey"), Message, Vector("highSignature")), "top leaf 2^18 - 1 verifies");
        Check.True(LeanSphincsN18.Verify(Vector("counterPublicKey"), Vector("counterMessage"), Vector("counterSignature")), "WOTS counter fedcc3cc verifies");
    }

    private static void SolidityCases()
    {
        const int size = 2 * N + MessageSize + SignatureSize;
        byte[] data = Check.ReadVerifiedData("LeanSphincsN18Solidity.bin",
            "d176f7b9f74a0eb986cd684395de713c4e038b83f002b7d339263d5f2b7919c4");
        Check.Equal(35 * size, data.Length);
        for (int i = 0; i < 35; i++)
        {
            ReadOnlySpan<byte> record = data.AsSpan(i * size, size);
            ReadOnlySpan<byte> key = record[..(2 * N)];
            ReadOnlySpan<byte> message = record.Slice(2 * N, MessageSize);
            ReadOnlySpan<byte> signature = record[(2 * N + MessageSize)..];
            Check.Equal(i < 10, LeanSphincsN18.Verify(key, message, signature), $"Solidity case {i}");
        }
    }

    /// <summary>A key and a signature of evm/sphincs.py: the seed 0^32, the standard profile, the message 00 … 23.</summary>
    private static void PythonVector()
    {
        using LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(new byte[32], LeanSphincsN18Profile.Standard, maxDegreeOfParallelism: 0);
        Check.Equal(Vector("zeroPublicKey"), key.PublicKey, "public key of the zero seed");
        byte[] message = Ramp(36, 0);
        Check.Equal(Vector("zeroSignature"), Sign(key, message), "signature of sphincs.py");
        Check.True(LeanSphincsN18.Verify(key.PublicKey, message, Vector("zeroSignature")), "it verifies");
    }

    /// <summary>The rejections of the specification's tests, and a changed bit in every part of a signature.</summary>
    private static void Rejections()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        Check.True(!LeanSphincsN18.Verify(publicKey, Message.Reverse().ToArray(), signature), "reversed message");
        byte[] last = (byte[])signature.Clone();
        last[^1] ^= 1;
        Check.True(!LeanSphincsN18.Verify(publicKey, Message, last), "last bit of the signature");

        byte[] high = Vector("highSignature"), highKey = Vector("highPublicKey");
        byte[] sum341 = (byte[])high.Clone();
        byte[] wots = Vector("sum341Wots");
        Check.Equal("9d540f64cc56f61e7d3b02a3093a1bff8369254225b7c3576ae67c8830368710",
            Convert.ToHexStringLower(SHA256.HashData(wots)), "sum341Wots");
        wots.CopyTo(sum341, LayerOffset(1));
        Check.True(!LeanSphincsN18.Verify(highKey, Message, sum341), "digit sum 341");
        Check.True(!LeanSphincsN18.Verify(highKey, Message, high[..^1]), "a byte short");
        Check.True(!LeanSphincsN18.Verify(highKey, Message, [.. high, 0]), "a byte long");

        byte[] rootBitKey = Vector("rootBitPublicKey"), rootBitSignature = Vector("rootBitSignature");
        highKey[^1] ^= 1;
        Check.Equal(highKey.AsSpan(), rootBitKey, "rootBitPublicKey differs only in the last bit");
        Check.Equal("19e7e49ccd068a753a0e5ac1fed966ec3f2c576628009646df438964ddc4bd48",
            Convert.ToHexStringLower(SHA256.HashData(rootBitSignature)), "rootBitSignature");
        Check.True(!LeanSphincsN18.Verify(rootBitKey, Message, rootBitSignature), "root one bit away");

        Random random = new(36);
        int[] starts = [0, N, LayerOffset(0), LayerOffset(1), LayerOffset(2), LeanSphincsN18.SignatureSize];
        for (int part = 0; part + 1 < starts.Length; part++)
        {
            for (int round = 0; round < 8; round++)
            {
                byte[] changed = (byte[])signature.Clone();
                changed[random.Next(starts[part], starts[part + 1])] ^= (byte)(1 << random.Next(8));
                Check.True(!LeanSphincsN18.Verify(publicKey, Message, changed), $"a bit of signature part {part}");
            }
        }
        for (int i = 0; i < LeanSphincsN18.PublicKeySize; i += 7)
        {
            byte[] changed = (byte[])publicKey.Clone();
            changed[i] ^= 0x80;
            Check.True(!LeanSphincsN18.Verify(changed, Message, signature), "a bit of the public key");
        }
    }

    private static void Failures()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        Check.True(!LeanSphincsN18.Verify(publicKey[..^1], Message, signature), "short public key");
        Check.True(!LeanSphincsN18.Verify(publicKey, Message[..^1], signature), "short message");
        Check.True(!LeanSphincsN18.Verify(publicKey, [.. Message, 0], signature), "long message");
        Check.Throws<ArgumentException>(() => LeanSphincsN18PrivateKey.FromSeed(new byte[31]), "short seed");
        Check.Throws<ArgumentOutOfRangeException>(() => LeanSphincsN18PrivateKey.FromSeed(new byte[32], (LeanSphincsN18Profile)11), "undefined profile");
        LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(Seed);
        Check.Throws<ArgumentException>(() => key.Sign(new byte[32], new byte[LeanSphincsN18.SignatureSize]), "32-byte message");
        Check.Throws<ArgumentException>(() => key.Sign(Message, new byte[LeanSphincsN18.SignatureSize - 1]), "short signature buffer");
        key.Dispose();
        Check.Throws<ObjectDisposedException>(() => key.Sign(Message, new byte[LeanSphincsN18.SignatureSize]), "disposed key");
        Check.Equal(Vector("publicKey"), key.PublicKey, "the public key outlives the key");
    }

    private static void Parallelism()
    {
        using LeanSphincsN18PrivateKey one = LeanSphincsN18PrivateKey.FromSeed(Seed, LeanSphincsN18Profile.Standard, 1);
        Check.Equal(Vector("publicKey"), one.PublicKey, "single-threaded key generation");
        for (int i = 0; i < 4; i++)
        {
            byte[] message = Check.Bytes($"leanSPHINCS n18 message {i}", 36);
            byte[] signature = Sign(one, message, 1);
            Check.Equal(signature, Sign(one, message, 0), "signature with all processors");
            Check.True(LeanSphincsN18.Verify(one.PublicKey, message, signature), "it verifies");
        }
    }

    /// <summary>
    /// The automated profile keeps the whole top tree: no surrogates, a different public key for the same seed, and a
    /// signature path read entirely from the kept tree.
    /// </summary>
    private static void AutomatedProfile()
    {
        using LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(Seed, LeanSphincsN18Profile.Automated, maxDegreeOfParallelism: 0);
        Check.Equal(AutomatedP, key.PublicKey[..N], "P of the automated profile");
        Check.True(!key.PublicKey.SequenceEqual(Vector("publicKey")), "the profile changes the public key");
        for (int i = 0; i < 4; i++)
        {
            byte[] message = Check.Bytes($"leanSPHINCS n18 automated message {i}", 36);
            byte[] signature = Sign(key, message, 0);
            Check.True(LeanSphincsN18.Verify(key.PublicKey, message, signature), "automated signature verifies");
            signature[^1] ^= 1;
            Check.True(!LeanSphincsN18.Verify(key.PublicKey, message, signature), "a changed top path is rejected");
        }
    }
}
