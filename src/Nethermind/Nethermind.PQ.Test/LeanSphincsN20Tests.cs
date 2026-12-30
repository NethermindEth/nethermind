// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Ethereum.LeanSphincs;
using NUnit.Framework;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;

namespace Nethermind.PQ.Test;

/// <summary>
/// leanSPHINCS of ethereum/lean-sphincs (<see cref="LeanSphincsN20"/>): the known answers of its Lean specification
/// (formal/Tests/Spec.lean), its Python and Solidity vectors, parts of key generation and signing, rejections and both
/// profiles. The vectors are in Data/LeanSphincsN20Vectors.txt.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class LeanSphincsN20Tests
{
    private static readonly Dictionary<string, string> Vectors = TestData.DataFields("LeanSphincsN20Vectors.txt");

    private static byte[] Vector(string name) => TestData.FromHex(Vectors[name]);

    /// <summary>The bytes <c>first, first + 1, …</c>.</summary>
    private static byte[] Ramp(int length, int first) => Enumerable.Range(0, length).Select(i => (byte)(first + i)).ToArray();

    private static readonly byte[] Seed = Ramp(32, 0x80);
    private static readonly byte[] Message = Ramp(40, 0xa0);

    // First 20 bytes of the SHAKE256 output in evm/sphincs.py keygen for seed 80 … 9f and b = 20.
    private static readonly byte[] AutomatedP = TestData.FromHex("b20d6e71ba51b0689e34ba5f912d0d3400bc0fb6");

    private static byte[] Sign(LeanSphincsN20PrivateKey key, byte[] message, int threads = 1)
    {
        byte[] signature = new byte[LeanSphincsN20.SignatureSize];
        key.Sign(message, signature, threads);
        return signature;
    }

    [Test]
    public void Sizes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSphincsN20.PublicKeySize, Is.EqualTo(40), "public key size");
            Assert.That(LeanSphincsN20.MessageSize, Is.EqualTo(40), "message size");
            Assert.That(LeanSphincsN20.SignatureSize, Is.EqualTo(6772), "signature size (SIG)");
            Assert.That(Context.Length, Is.EqualTo(ContextSize), "context length");
            Assert.That(ContextSize, Is.EqualTo(18), "context size");
            // R (20), FORS (17 * 11 * 20 = 3,740), then per layer the counter, 40 chain values and the path (5, 5, 20).
            Assert.That(LayerOffset(0), Is.EqualTo(3760), "layer 0 offset");
            Assert.That(LayerOffset(1), Is.EqualTo(3760 + 804 + 5 * 20), "layer 1 offset");
            Assert.That(LayerOffset(2), Is.EqualTo(3760 + 2 * (804 + 5 * 20)), "layer 2 offset");
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LayerOffset(2) + 804 + 20 * 20, Is.EqualTo(LeanSphincsN20.SignatureSize), "layer 2 ends the signature");
            Assert.That(LeanSphincsN20.SignatureLimit(LeanSphincsN20Profile.Standard), Is.EqualTo(130_687L), "standard limit");
            Assert.That(LeanSphincsN20.SignatureLimit(LeanSphincsN20Profile.Automated), Is.EqualTo(33_981_680L), "automated limit");
        }
    }

    /// <summary>The address layout, the split of a digest and the positions of an index, against direct definitions.</summary>
    [Test]
    public void Digest()
    {
        byte[] address = new byte[AddressSize];
        WriteAddress(address, 2, 0x0102030405060708, 9, 0x0a0b0c0d, 0x0e0f1011, 0x12131415);
        Assert.That(address, Is.EqualTo(TestData.FromHex("02" + "0102030405060708" + "09" + "0a0b0c0d" + "0e0f1011" + "12131415")), "address layout");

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
                Assert.That(indices[c], Is.EqualTo((int)((bits >> (176 - A * (c + 1))) & 1023)), "FORS index");
            uint expected = ((uint)hash[22] << 24 | (uint)hash[23] << 16 | (uint)hash[24] << 8 | hash[25]) % (1u << 25) << 5 | (uint)(hash[26] % 32);
            Assert.That(index, Is.EqualTo(expected), "hypertree index");
            int[] heights = [5, 5, 20];
            for (int layer = 0; layer < 3; layer++)
            {
                uint e = index >> heights.Take(layer).Sum();
                Position(index, layer, out ulong tree, out uint leaf);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(tree, Is.EqualTo((ulong)(e >> heights[layer])), "tree");
                    Assert.That(leaf, Is.EqualTo(e % (1u << heights[layer])), "leaf");
                }
            }
        }
    }

    /// <summary>The parts of key generation that the specification's tests state for the seed 80 … 9f.</summary>
    [Test]
    public void KeyGenerationParts()
    {
        byte[] p = new byte[N], prf = new byte[32];
        LeanSphincsN20Signer.DeriveKeys(Seed, 10, p, prf);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(p, Is.EqualTo(Vector("P")), "P");
            Assert.That(prf, Is.EqualTo(Vector("prf")), "SK.prf");
        }

        byte[] leaves = new byte[8 * N];
        LeanSphincsN20Signer.WotsLeavesX8(p, Seed, 2, 0, 0, leaves);
        Assert.That(leaves.AsSpan(0, N).ToArray(), Is.EqualTo(Vector("wotsPk0")), "wotsPk of top leaf 0");
        LeanSphincsN20Signer.WotsLeavesX8(p, Seed, 2, 0, 1016, leaves);
        Assert.That(leaves.AsSpan(7 * N, N).ToArray(), Is.EqualTo(Vector("wotsPk1023")), "wotsPk of top leaf 1023");

        byte[] surrogates = new byte[(TopHeight - 10) * N];
        LeanSphincsN20Signer.Secrets(p, Seed, 2, 0, Surrogate, 0, 0, surrogates);
        Assert.That(surrogates, Is.EqualTo(Vector("surrogates")), "surrogates");

        LeanSphincsN20Signer.DeriveKeys(Seed, 20, p, prf);
        Assert.That(p, Is.EqualTo(AutomatedP), "automated profile derivation");
    }

    /// <summary>The key and signature of the specification's tests, the randomizer, and the high-leaf signature.</summary>
    [Test]
    public void SpecVectors()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
        Assert.That(key.PublicKey.ToArray(), Is.EqualTo(Vector("publicKey")), "public key of the seed 80 … 9f");
        byte[] signature = Sign(key, Message);
        Assert.That(signature, Is.EqualTo(Vector("signature")), "signature of the message a0 … c3");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signature.AsSpan(0, N).ToArray(), Is.EqualTo(Vector("R")), "randomizer");
            Assert.That(LeanSphincsN20.Verify(key.PublicKey, Message, signature), Is.True, "the signature verifies");
        }

        byte[] overlapping = new byte[LeanSphincsN20.SignatureSize];
        foreach (int offset in new[] { 0, N - 1, N })
        {
            Message.CopyTo(overlapping, offset);
            key.Sign(overlapping.AsSpan(offset, Message.Length), overlapping);
            Assert.That(overlapping, Is.EqualTo(signature), $"message at offset {offset} in the signature buffer");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSphincsN20.Verify(Vector("highPublicKey"), Message, Vector("highSignature")), Is.True, "top leaf 2^20 - 1 verifies");
            Assert.That(LeanSphincsN20.Verify(Vector("counterPublicKey"), Vector("counterMessage"), Vector("counterSignature")), Is.True, "WOTS counter fedcc9c1 verifies");
        }
    }

    [Test]
    public void SolidityCases()
    {
        const int size = 2 * N + MessageSize + SignatureSize;
        byte[] data = TestData.ReadVerifiedData("LeanSphincsN20Solidity.bin",
            "dd77e92a77e02f7891d705c8e9c8c0656ad4ac7c1c544c7a520e4e0a31b5c04a");
        Assert.That(data.Length, Is.EqualTo(37 * size));
        Span<byte> nodes = stackalloc byte[LeanSphincsN20Vector.RootBufferSize];
        for (int i = 0; i < 37; i++)
        {
            ReadOnlySpan<byte> record = data.AsSpan(i * size, size);
            ReadOnlySpan<byte> key = record[..(2 * N)];
            ReadOnlySpan<byte> message = record.Slice(2 * N, MessageSize);
            ReadOnlySpan<byte> signature = record[(2 * N + MessageSize)..];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeanSphincsN20.VerifyScalar(key, message, signature), Is.EqualTo(i < 10), $"scalar Solidity case {i}");
                Assert.That(LeanSphincsN20.Verify(key, message, signature), Is.EqualTo(i < 10), $"Solidity case {i}");
            }
            // The six cases after the valid signatures miss the target on either side at each layer.
            if (i is >= 10 and < 16)
                Assert.That(LeanSphincsN20Vector.RecoverRoots(key, message, MessageSize, signature, 1, nodes), Is.EqualTo(0), $"digit sum at layer {(i - 10) / 2}, case {i}");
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
            for (int k = 0; k < length; k++) Assert.That(results[k], Is.EqualTo(expected[k]), $"batch of {length}, lane {k}");
        }

        // The middle six lanes must fail before comparing roots. The lanes on either side stay valid.
        Load(0, 0);
        for (int k = 1; k <= 6; k++) Load(k, 9 + k);
        Load(7, 1);
        Span<byte> nodes = stackalloc byte[LeanSphincsN20Vector.RootBufferSize];
        Assert.That(LeanSphincsN20Vector.RecoverRoots(keys, messages, MessageSize, signatures, 8, nodes), Is.EqualTo(0b1000_0001), "digit-sum rejection mask");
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
            Assert.That(expected[k], Is.False, "changed authentication path");
        }
        VerifyCases(count, shared: true);
        VerifyCases(count, shared: true, threads: 0);
        foreach (byte[] input in new[] { keys, messages, signatures })
            Assert.That(() => LeanSphincsN20.VerifyBatch(keys, messages, signatures,
                MemoryMarshal.Cast<byte, bool>(input.AsSpan(0, results.Length))), Throws.InstanceOf<ArgumentException>(), "results overlap an input");
        Assert.That(() => LeanSphincsN20.VerifyBatch(keys, messages.AsSpan(0, LeanSphincsN20.MessageSize),
            signatures, MemoryMarshal.Cast<byte, bool>(messages.AsSpan(0, results.Length)), 2), Throws.InstanceOf<ArgumentException>(), "results overlap the shared message");
        foreach (int delta in new[] { -1, 1 })
        {
            Assert.That(() => LeanSphincsN20.VerifyBatch(new byte[keys.Length + delta], messages, signatures, results), Throws.InstanceOf<ArgumentException>(), "batch key length");
            Assert.That(() => LeanSphincsN20.VerifyBatch(keys, new byte[messages.Length + delta], signatures, results), Throws.InstanceOf<ArgumentException>(), "batch message length");
            Assert.That(() => LeanSphincsN20.VerifyBatch(keys, messages, new byte[signatures.Length + delta], results), Throws.InstanceOf<ArgumentException>(), "batch signature length");
        }
    }

    /// <summary>A key and a signature of evm/sphincs.py: the seed 0^32, the standard profile, the message 00 … 27.</summary>
    [Test]
    public void PythonVector()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(new byte[32], LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
        Assert.That(key.PublicKey.ToArray(), Is.EqualTo(Vector("zeroPublicKey")), "public key of the zero seed");
        byte[] message = Ramp(40, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Sign(key, message), Is.EqualTo(Vector("zeroSignature")), "signature of sphincs.py");
            Assert.That(LeanSphincsN20.Verify(key.PublicKey, message, Vector("zeroSignature")), Is.True, "it verifies");
        }
    }

    /// <summary>The rejections of the specification's tests, and a changed bit in every part of a signature.</summary>
    [Test]
    public void Rejections()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        Assert.That(LeanSphincsN20.Verify(publicKey, Message.Reverse().ToArray(), signature), Is.False, "reversed message");
        byte[] last = (byte[])signature.Clone();
        last[^1] ^= 1;
        Assert.That(LeanSphincsN20.Verify(publicKey, Message, last), Is.False, "last bit of the signature");

        byte[] high = Vector("highSignature"), highKey = Vector("highPublicKey");
        byte[] sum376 = (byte[])high.Clone();
        byte[] wots = Vector("sum376Wots");
        Assert.That(Convert.ToHexStringLower(SHA256.HashData(wots)), Is.EqualTo("2d3dc787191810d295f2ab4dc6ec9897e24fc5a7a75100ff1046d7edc6844609"), "sum376Wots");
        wots.CopyTo(sum376, LayerOffset(1));
        Assert.That(LeanSphincsN20.Verify(highKey, Message, sum376), Is.False, "digit sum 376");
        foreach (byte[] wrongLength in new byte[][] { high[..^1], [.. high, 0] })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeanSphincsN20.Verify(highKey, Message, wrongLength), Is.False, "wrong signature length");
                Assert.That(LeanSphincsN20.VerifyScalar(highKey, Message, wrongLength), Is.False, "wrong signature length, scalar");
            }
        }

        byte[] rootBitKey = Vector("rootBitPublicKey"), rootBitSignature = Vector("rootBitSignature");
        highKey[^1] ^= 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rootBitKey, Is.EqualTo(highKey), "rootBitPublicKey differs only in the last bit");
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(rootBitSignature)), Is.EqualTo("e522334b3a701c3d4ea30c8055aa86c67d9cfd4ce9eadfd26049ce38f36f9431"), "rootBitSignature");
            Assert.That(LeanSphincsN20.Verify(rootBitKey, Message, rootBitSignature), Is.False, "root one bit away");
        }

        Random random = new(40);
        int[] starts = [0, N, LayerOffset(0), LayerOffset(1), LayerOffset(2), LeanSphincsN20.SignatureSize];
        for (int part = 0; part + 1 < starts.Length; part++)
        {
            for (int round = 0; round < 8; round++)
            {
                byte[] changed = (byte[])signature.Clone();
                changed[random.Next(starts[part], starts[part + 1])] ^= (byte)(1 << random.Next(8));
                Assert.That(LeanSphincsN20.Verify(publicKey, Message, changed), Is.False, $"a bit of signature part {part}");
            }
        }
        for (int i = 0; i < LeanSphincsN20.PublicKeySize; i += 7)
        {
            byte[] changed = (byte[])publicKey.Clone();
            changed[i] ^= 0x80;
            Assert.That(LeanSphincsN20.Verify(changed, Message, signature), Is.False, "a bit of the public key");
        }
    }

    [Test]
    public void Failures()
    {
        byte[] publicKey = Vector("publicKey"), signature = Vector("signature");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSphincsN20.Verify(publicKey[..^1], Message, signature), Is.False, "short public key");
            Assert.That(LeanSphincsN20.Verify(publicKey, Message[..^1], signature), Is.False, "short message");
            Assert.That(LeanSphincsN20.Verify(publicKey, [.. Message, 0], signature), Is.False, "long message");
            Assert.That(() => LeanSphincsN20PrivateKey.FromSeed(new byte[31]), Throws.InstanceOf<ArgumentException>(), "short seed");
            Assert.That(() => LeanSphincsN20PrivateKey.FromSeed(new byte[32], (LeanSphincsN20Profile)11), Throws.InstanceOf<ArgumentOutOfRangeException>(), "undefined profile");
        }
        LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed);
        Assert.That(() => key.Sign(new byte[36], new byte[LeanSphincsN20.SignatureSize]), Throws.InstanceOf<ArgumentException>(), "36-byte message");
        Assert.That(() => key.Sign(Message, new byte[LeanSphincsN20.SignatureSize - 1]), Throws.InstanceOf<ArgumentException>(), "short signature buffer");
        key.Dispose();
        Assert.That(() => key.Sign(Message, new byte[LeanSphincsN20.SignatureSize]), Throws.InstanceOf<ObjectDisposedException>(), "disposed key");
        Assert.That(key.PublicKey.ToArray(), Is.EqualTo(Vector("publicKey")), "the public key outlives the key");
    }

    [Test]
    public void Parallelism()
    {
        using LeanSphincsN20PrivateKey one = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Standard, 1);
        Assert.That(one.PublicKey.ToArray(), Is.EqualTo(Vector("publicKey")), "single-threaded key generation");
        for (int i = 0; i < 4; i++)
        {
            byte[] message = TestData.Bytes($"leanSPHINCS n20 message {i}", 40);
            byte[] signature = Sign(one, message, 1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Sign(one, message, 0), Is.EqualTo(signature), "signature with all processors");
                Assert.That(LeanSphincsN20.Verify(one.PublicKey, message, signature), Is.True, "it verifies");
            }
        }
    }

    /// <summary>
    /// The automated profile keeps the whole top tree: no surrogates, a different public key for the same seed, and a
    /// signature path read entirely from the kept tree.
    /// </summary>
    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void AutomatedProfile()
    {
        using LeanSphincsN20PrivateKey key = LeanSphincsN20PrivateKey.FromSeed(Seed, LeanSphincsN20Profile.Automated, maxDegreeOfParallelism: 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(key.PublicKey[..N].ToArray(), Is.EqualTo(AutomatedP), "P of the automated profile");
            Assert.That(key.PublicKey.SequenceEqual(Vector("publicKey")), Is.False, "the profile changes the public key");
        }
        for (int i = 0; i < 4; i++)
        {
            byte[] message = TestData.Bytes($"leanSPHINCS n20 automated message {i}", 40);
            byte[] signature = Sign(key, message, 0);
            Assert.That(LeanSphincsN20.Verify(key.PublicKey, message, signature), Is.True, "automated signature verifies");
            signature[^1] ^= 1;
            Assert.That(LeanSphincsN20.Verify(key.PublicKey, message, signature), Is.False, "a changed top path is rejected");
        }
    }
}
