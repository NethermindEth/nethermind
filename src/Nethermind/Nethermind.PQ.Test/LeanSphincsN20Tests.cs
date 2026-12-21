using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Ethereum.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;

/// <summary>
/// leanSPHINCS of ethereum/lean-sphincs (<see cref="LeanSphincsN20"/>): the known answers of its Lean specification
/// (formal/Tests/Spec.lean), its Python and Solidity vectors, parts of key generation and signing, rejections and both
/// profiles. The vectors are in Data/LeanSphincsN20Vectors.txt, written by scripts/extract-lean-sphincs-vectors.py.
/// </summary>
internal static class LeanSphincsN20Tests
{
    private static readonly Dictionary<string, string> Vectors = Check.DataFields("LeanSphincsN20Vectors.txt");

    private static byte[] Vector(string name) => Check.FromHex(Vectors[name]);

    /// <summary>The bytes <c>first, first + 1, …</c>.</summary>
    private static byte[] Ramp(int length, int first) => Enumerable.Range(0, length).Select(i => (byte)(first + i)).ToArray();

    private static readonly byte[] Seed = Ramp(32, 0x80);
    private static readonly byte[] Message = Ramp(40, 0xa0);

    // First 20 bytes of the SHAKE256 output in evm/sphincs.py keygen for seed 80 … 9f and b = 20.
    private static readonly byte[] AutomatedP = Check.FromHex("b20d6e71ba51b0689e34ba5f912d0d3400bc0fb6");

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

    private static byte[] Sign(LeanSphincsN20PrivateKey key, byte[] message, int threads = 1)
    {
        byte[] signature = new byte[LeanSphincsN20.SignatureSize];
        key.Sign(message, signature, threads);
        return signature;
    }

    private static void Sizes()
    {
        Check.Equal(40, LeanSphincsN20.PublicKeySize, "public key size");
        Check.Equal(40, LeanSphincsN20.MessageSize, "message size");
        Check.Equal(6772, LeanSphincsN20.SignatureSize, "signature size (SIG)");
        Check.Equal(ContextSize, Context.Length, "context length");
        Check.Equal(18, ContextSize, "context size");
        // R (20), FORS (17 * 11 * 20 = 3,740), then per layer the counter, 40 chain values and the path (5, 5, 20).
        Check.Equal(3760, LayerOffset(0), "layer 0 offset");
        Check.Equal(3760 + 804 + 5 * 20, LayerOffset(1), "layer 1 offset");
        Check.Equal(3760 + 2 * (804 + 5 * 20), LayerOffset(2), "layer 2 offset");
        Check.Equal(LeanSphincsN20.SignatureSize, LayerOffset(2) + 804 + 20 * 20, "layer 2 ends the signature");
        Check.Equal(130_687L, LeanSphincsN20.SignatureLimit(LeanSphincsN20Profile.Standard), "standard limit");
        Check.Equal(33_981_680L, LeanSphincsN20.SignatureLimit(LeanSphincsN20Profile.Automated), "automated limit");
    }

    /// <summary>The address layout, the split of a digest and the positions of an index, against direct definitions.</summary>
    private static void Digest()
    {
        byte[] address = new byte[AddressSize];
        WriteAddress(address, 2, 0x0102030405060708, 9, 0x0a0b0c0d, 0x0e0f1011, 0x12131415);
        Check.Equal(Check.FromHex("02" + "0102030405060708" + "09" + "0a0b0c0d" + "0e0f1011" + "12131415"), address, "address layout");

        Random random = new(20);
        byte[] hash = new byte[32];
        int[] indices = new int[K];
        for (int round = 0; round < 1002; round++)
        {
            if (round < 2) hash.AsSpan().Fill(round == 0 ? (byte)0x00 : (byte)0xFF);
            else random.NextBytes(hash);
            uint index = SplitDigest(hash, indices);
            System.Numerics.BigInteger bits = new(hash.AsSpan(0, 22), isUnsigned: true, isBigEndian: true);
            for (int c = 0; c < K; c++)
                Check.Equal((int)((bits >> (176 - A * (c + 1))) & 1023), indices[c], "FORS index");
            uint expected = ((uint)hash[22] << 24 | (uint)hash[23] << 16 | (uint)hash[24] << 8 | hash[25]) % (1u << 25) << 5 | (uint)(hash[26] % 32);
            Check.Equal(expected, index, "hypertree index");
            int[] heights = [5, 5, 20];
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
        LeanSphincsN20Signer.DeriveKeys(Seed, 10, p, prf);
        Check.Equal(Vector("P"), p, "P");
        Check.Equal(Vector("prf"), prf, "SK.prf");

        byte[] leaves = new byte[8 * N];
        LeanSphincsN20Signer.WotsLeavesX8(p, Seed, 2, 0, 0, leaves);
        Check.Equal(Vector("wotsPk0"), leaves.AsSpan(0, N), "wotsPk of top leaf 0");
        LeanSphincsN20Signer.WotsLeavesX8(p, Seed, 2, 0, 1016, leaves);
        Check.Equal(Vector("wotsPk1023"), leaves.AsSpan(7 * N, N), "wotsPk of top leaf 1023");

        byte[] surrogates = new byte[(TopHeight - 10) * N];
        LeanSphincsN20Signer.Secrets(p, Seed, 2, 0, Surrogate, 0, 0, surrogates);
        Check.Equal(Vector("surrogates"), surrogates, "surrogates");

        LeanSphincsN20Signer.DeriveKeys(Seed, 20, p, prf);
        Check.Equal(AutomatedP, p, "automated profile derivation");
    }

    /// <summary>The key and signature of the specification's tests, the randomizer, and the high-leaf signature.</summary>
    private static void SpecVectors()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
        Check.Equal(Vector("publicKey"), key.PublicKey, "public key of the seed 80 … 9f");
        byte[] signature = Sign(key, Message);
        Check.Equal(Vector("signature"), signature, "signature of the message a0 … c3");
        Check.Equal(Vector("R"), signature.AsSpan(0, N), "randomizer");
        Check.True(LeanSphincsN20.Verify(key.PublicKey, Message, signature), "the signature verifies");

        byte[] overlapping = new byte[LeanSphincsN20.SignatureSize];
        foreach (int offset in new[] { 0, N - 1, N })
        {
            Message.CopyTo(overlapping, offset);
            key.Sign(overlapping.AsSpan(offset, Message.Length), overlapping);
            Check.Equal(signature, overlapping, $"message at offset {offset} in the signature buffer");
        }

        Check.True(LeanSphincsN20.Verify(Vector("highPublicKey"), Message, Vector("highSignature")), "top leaf 2^20 - 1 verifies");
        Check.True(LeanSphincsN20.Verify(Vector("counterPublicKey"), Vector("counterMessage"), Vector("counterSignature")), "WOTS counter fedcc9c1 verifies");
    }

    private static void SolidityCases()
    {
        const int size = 2 * N + MessageSize + SignatureSize;
        byte[] data = Check.ReadVerifiedData("LeanSphincsN20Solidity.bin",
            "dd77e92a77e02f7891d705c8e9c8c0656ad4ac7c1c544c7a520e4e0a31b5c04a");
        Check.Equal(37 * size, data.Length);
        Span<byte> nodes = stackalloc byte[LeanSphincsN20Vector.RootBufferSize];
        for (int i = 0; i < 37; i++)
        {
            ReadOnlySpan<byte> record = data.AsSpan(i * size, size);
            ReadOnlySpan<byte> key = record[..(2 * N)];
            ReadOnlySpan<byte> message = record.Slice(2 * N, MessageSize);
            ReadOnlySpan<byte> signature = record[(2 * N + MessageSize)..];
            Check.Equal(i < 10, LeanSphincsN20.VerifyScalar(key, message, signature), $"scalar Solidity case {i}");
            Check.Equal(i < 10, LeanSphincsN20.Verify(key, message, signature), $"Solidity case {i}");
            // The six cases after the valid signatures miss the target on either side at each layer.
            if (i is >= 10 and < 16)
                Check.Equal(0, LeanSphincsN20Vector.RecoverRoots(key, message, MessageSize, signature, 1, nodes),
                    $"digit sum at layer {(i - 10) / 2}, case {i}");
        }
        BatchCases(data);
    }

    private static void BatchCases(byte[] data)
    {
        const int count = 19, size = 2 * N + MessageSize + SignatureSize;
        byte[] keys = new byte[count * 2 * N], messages = new byte[count * MessageSize], signatures = new byte[count * SignatureSize];
        bool[] results = new bool[count], expected = new bool[count];

        void Load(int k, int record)
        {
            ReadOnlySpan<byte> input = data.AsSpan(record * size, size);
            input[..(2 * N)].CopyTo(keys.AsSpan(k * 2 * N));
            input.Slice(2 * N, MessageSize).CopyTo(messages.AsSpan(k * MessageSize));
            input[(2 * N + MessageSize)..].CopyTo(signatures.AsSpan(k * SignatureSize));
            expected[k] = record < 10;
        }

        void VerifyCases(int length, bool shared = false, int threads = 1)
        {
            for (int k = 0; k < length; k++) results[k] = !expected[k];
            LeanSphincsN20.VerifyBatch(keys.AsSpan(0, length * 2 * N), messages.AsSpan(0, (shared ? 1 : length) * MessageSize),
                signatures.AsSpan(0, length * SignatureSize), results.AsSpan(0, length), threads);
            for (int k = 0; k < length; k++) Check.Equal(expected[k], results[k], $"batch of {length}, lane {k}");
        }

        // The middle six lanes must fail before comparing roots. The lanes on either side stay valid.
        Load(0, 0);
        for (int k = 1; k <= 6; k++) Load(k, 9 + k);
        Load(7, 1);
        Span<byte> nodes = stackalloc byte[LeanSphincsN20Vector.RootBufferSize];
        Check.Equal(0b1000_0001, LeanSphincsN20Vector.RecoverRoots(keys, messages, MessageSize, signatures, 8, nodes),
            "digit-sum rejection mask");
        VerifyCases(8);

        // Rotate each case through every lane, including all-valid and all-invalid groups.
        for (int i = 0; i < data.Length / size; i++)
        {
            for (int k = 0; k < 8; k++) Load(k, (i + k) % (data.Length / size));
            VerifyCases(8);
        }
        for (int k = 0; k < count; k++) Load(k, k % 10);
        for (int length = 0; length <= count; length++) VerifyCases(length);
        VerifyCases(count, threads: 2);
        for (int k = 0; k < count; k++) Load(k, k);
        VerifyCases(count);
        VerifyCases(count, threads: 2);
        for (int k = 0; k < count; k++) Load(k, 0);
        for (int k = 1; k < count; k += 2)
        {
            signatures[(k + 1) * SignatureSize - 1] ^= 1;
            expected[k] = LeanSphincsN20Core.Verify(keys.AsSpan(k * 2 * N, 2 * N), messages.AsSpan(0, MessageSize),
                signatures.AsSpan(k * SignatureSize, SignatureSize));
            Check.True(!expected[k], "changed authentication path");
        }
        VerifyCases(count, shared: true);
        VerifyCases(count, shared: true, threads: 0);
        foreach (byte[] input in new[] { keys, messages, signatures })
            Check.Throws<ArgumentException>(() => LeanSphincsN20.VerifyBatch(keys, messages, signatures,
                MemoryMarshal.Cast<byte, bool>(input.AsSpan(0, results.Length))), "results overlap an input");
        Check.Throws<ArgumentException>(() => LeanSphincsN20.VerifyBatch(keys, messages.AsSpan(0, LeanSphincsN20.MessageSize),
            signatures, MemoryMarshal.Cast<byte, bool>(messages.AsSpan(0, results.Length)), 2), "results overlap the shared message");
        foreach (int delta in new[] { -1, 1 })
        {
            Check.Throws<ArgumentException>(() => LeanSphincsN20.VerifyBatch(new byte[keys.Length + delta], messages, signatures, results), "batch key length");
            Check.Throws<ArgumentException>(() => LeanSphincsN20.VerifyBatch(keys, new byte[messages.Length + delta], signatures, results), "batch message length");
            Check.Throws<ArgumentException>(() => LeanSphincsN20.VerifyBatch(keys, messages, new byte[signatures.Length + delta], results), "batch signature length");
        }
    }

    /// <summary>A key and a signature of evm/sphincs.py: the seed 0^32, the standard profile, the message 00 … 27.</summary>
    private static void PythonVector()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(new byte[32], LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
        Check.Equal(Vector("zeroPublicKey"), key.PublicKey, "public key of the zero seed");
        byte[] message = Ramp(40, 0);
        Check.Equal(Vector("zeroSignature"), Sign(key, message), "signature of sphincs.py");
        Check.True(LeanSphincsN20.Verify(key.PublicKey, message, Vector("zeroSignature")), "it verifies");
    }

    /// <summary>The rejections of the specification's tests, and a changed bit in every part of a signature.</summary>
    private static void Rejections()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        Check.True(!LeanSphincsN20.Verify(publicKey, Message.Reverse().ToArray(), signature), "reversed message");
        byte[] last = (byte[])signature.Clone();
        last[^1] ^= 1;
        Check.True(!LeanSphincsN20.Verify(publicKey, Message, last), "last bit of the signature");

        byte[] high = Vector("highSignature"), highKey = Vector("highPublicKey");
        byte[] sum376 = (byte[])high.Clone();
        byte[] wots = Vector("sum376Wots");
        Check.Equal("2d3dc787191810d295f2ab4dc6ec9897e24fc5a7a75100ff1046d7edc6844609",
            Convert.ToHexStringLower(SHA256.HashData(wots)), "sum376Wots");
        wots.CopyTo(sum376, LayerOffset(1));
        Check.True(!LeanSphincsN20.Verify(highKey, Message, sum376), "digit sum 376");
        foreach (byte[] wrongLength in new byte[][] { high[..^1], [.. high, 0] })
        {
            Check.True(!LeanSphincsN20.Verify(highKey, Message, wrongLength), "wrong signature length");
            Check.True(!LeanSphincsN20.VerifyScalar(highKey, Message, wrongLength), "wrong signature length, scalar");
        }

        byte[] rootBitKey = Vector("rootBitPublicKey"), rootBitSignature = Vector("rootBitSignature");
        highKey[^1] ^= 1;
        Check.Equal(highKey.AsSpan(), rootBitKey, "rootBitPublicKey differs only in the last bit");
        Check.Equal("e522334b3a701c3d4ea30c8055aa86c67d9cfd4ce9eadfd26049ce38f36f9431",
            Convert.ToHexStringLower(SHA256.HashData(rootBitSignature)), "rootBitSignature");
        Check.True(!LeanSphincsN20.Verify(rootBitKey, Message, rootBitSignature), "root one bit away");

        Random random = new(40);
        int[] starts = [0, N, LayerOffset(0), LayerOffset(1), LayerOffset(2), LeanSphincsN20.SignatureSize];
        for (int part = 0; part + 1 < starts.Length; part++)
        {
            for (int round = 0; round < 8; round++)
            {
                byte[] changed = (byte[])signature.Clone();
                changed[random.Next(starts[part], starts[part + 1])] ^= (byte)(1 << random.Next(8));
                Check.True(!LeanSphincsN20.Verify(publicKey, Message, changed), $"a bit of signature part {part}");
            }
        }
        for (int i = 0; i < LeanSphincsN20.PublicKeySize; i += 7)
        {
            byte[] changed = (byte[])publicKey.Clone();
            changed[i] ^= 0x80;
            Check.True(!LeanSphincsN20.Verify(changed, Message, signature), "a bit of the public key");
        }
    }

    private static void Failures()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        Check.True(!LeanSphincsN20.Verify(publicKey[..^1], Message, signature), "short public key");
        Check.True(!LeanSphincsN20.Verify(publicKey, Message[..^1], signature), "short message");
        Check.True(!LeanSphincsN20.Verify(publicKey, [.. Message, 0], signature), "long message");
        Check.Throws<ArgumentException>(() => LeanSphincsN20PrivateKey.FromSeed(new byte[31]), "short seed");
        Check.Throws<ArgumentOutOfRangeException>(() => LeanSphincsN20PrivateKey.FromSeed(new byte[32], (LeanSphincsN20Profile)11), "undefined profile");
        LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed);
        Check.Throws<ArgumentException>(() => key.Sign(new byte[36], new byte[LeanSphincsN20.SignatureSize]), "36-byte message");
        Check.Throws<ArgumentException>(() => key.Sign(Message, new byte[LeanSphincsN20.SignatureSize - 1]), "short signature buffer");
        key.Dispose();
        Check.Throws<ObjectDisposedException>(() => key.Sign(Message, new byte[LeanSphincsN20.SignatureSize]), "disposed key");
        Check.Equal(Vector("publicKey"), key.PublicKey, "the public key outlives the key");
    }

    private static void Parallelism()
    {
        using LeanSphincsN20PrivateKey one = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Standard, 1);
        Check.Equal(Vector("publicKey"), one.PublicKey, "single-threaded key generation");
        for (int i = 0; i < 4; i++)
        {
            byte[] message = Check.Bytes($"leanSPHINCS n20 message {i}", 40);
            byte[] signature = Sign(one, message, 1);
            Check.Equal(signature, Sign(one, message, 0), "signature with all processors");
            Check.True(LeanSphincsN20.Verify(one.PublicKey, message, signature), "it verifies");
        }
    }

    /// <summary>
    /// The automated profile keeps the whole top tree: no surrogates, a different public key for the same seed, and a
    /// signature path read entirely from the kept tree.
    /// </summary>
    private static void AutomatedProfile()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Automated, maxDegreeOfParallelism: 0);
        Check.Equal(AutomatedP, key.PublicKey[..N], "P of the automated profile");
        Check.True(!key.PublicKey.SequenceEqual(Vector("publicKey")), "the profile changes the public key");
        for (int i = 0; i < 4; i++)
        {
            byte[] message = Check.Bytes($"leanSPHINCS n20 automated message {i}", 40);
            byte[] signature = Sign(key, message, 0);
            Check.True(LeanSphincsN20.Verify(key.PublicKey, message, signature), "automated signature verifies");
            signature[^1] ^= 1;
            Check.True(!LeanSphincsN20.Verify(key.PublicKey, message, signature), "a changed top path is rejected");
        }
    }
}
