// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Nethermind.PQ.Ethereum.LeanXmss;
using Nethermind.PQ.Hashing;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

public class LeanXmssTests
{
    private static readonly byte[] Seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] Message = Enumerable.Range(0, 40).Select(i => (byte)i).ToArray();

    [Test]
    public void Sizes()
    {
        Check.Equal(40, LeanXmss.PublicKeySize);
        Check.Equal(40, LeanXmss.MessageSize);
        Check.Equal(2264, LeanXmss.SignatureSize);
    }

    // EIP-8483 proof of possession, execution-specs #4183 at 69d2b689. These include index zero,
    // a non-palindromic index and the last leaf. The signed digest has eight trailing zero bytes.
    [Test]
    public void RegistrationProofs()
    {
        using JsonDocument document = JsonDocument.Parse(Check.ReadVerifiedData("leanxmss_pop_chain_1.json",
            "abce2b35a01781ab6ffb84ade9b2ab88908a2f4860abaaf23021c247e2ae179a"));
        JsonElement proofs = document.RootElement.GetProperty("proofs");
        Check.Equal(5, proofs.GetArrayLength());
        Check.Equal("0x1", document.RootElement.GetProperty("chainId").GetString() ?? "");
        byte[] domain = new byte[32], chainId = new byte[32];
        Keccak.Keccak256("leanXMSS registration proof of possession v1"u8, domain);
        chainId[^1] = 1;
        List<(byte[] Key, byte[] Message, byte[] Signature)> cases = [];
        foreach (JsonElement proof in proofs.EnumerateArray())
        {
            byte[] Field(string name) => Convert.FromHexString(proof.GetProperty(name).GetString().AsSpan(2));
            byte[] key = Field("xmssPubkey"), signature = Field("signature");
            byte[] message = new byte[40];
            Keccak.Keccak256([.. domain, .. chainId, .. Field("blsPubkey"), .. key], message);
            Check.True(LeanXmss.Verify(key, message, signature), "registration proof");
            cases.Add((key, message, signature));
            Check.True(!LeanXmss.Verify([.. key[20..], .. key[..20]], message, signature), "reversed key halves");
            message[^1] ^= 1;
            Check.True(!LeanXmss.Verify(key, message, signature), "changed padding");
            message[^1] ^= 1;
        }

        // Exercise all tail sizes and the transition to parallel processing, with both shared
        // and individual messages. A broken verifier that skips a lane must fail the check.
        const int max = 25;
        foreach (bool shared in new[] { false, true })
        {
            byte[] keys = new byte[max * LeanXmss.PublicKeySize], signatures = new byte[max * LeanXmss.SignatureSize];
            byte[] messages = new byte[(shared ? 1 : max) * LeanXmss.MessageSize];
            bool[] expected = new bool[max];
            for (int i = 0; i < max; i++)
            {
                (byte[] key, byte[] message, byte[] signature) = cases[shared ? 0 : i % cases.Count];
                key.CopyTo(keys, i * LeanXmss.PublicKeySize);
                message.CopyTo(messages, shared ? 0 : i * LeanXmss.MessageSize);
                int start = i * LeanXmss.SignatureSize;
                signature.CopyTo(signatures, start);
                if (i % 3 == 1) signatures[start + 3] ^= 1;
                if (i % 3 == 2) signatures[start + 100] ^= 1;
                expected[i] = i % 3 == 0;
            }
            foreach (int threads in new[] { 1, 3, 0 })
                for (int count = 0; count <= max; count++)
                {
                    bool[] results = expected.Take(count).Select(v => !v).ToArray();
                    LeanXmss.VerifyBatch(keys.AsSpan(0, count * LeanXmss.PublicKeySize),
                        messages.AsSpan(0, (shared ? 1 : count) * LeanXmss.MessageSize),
                        signatures.AsSpan(0, count * LeanXmss.SignatureSize), results, threads);
                    Check.True(results.AsSpan().SequenceEqual(expected.AsSpan(0, count)), $"batch {count}, shared {shared}, threads {threads}");
                }
        }
    }

    [Test]
    public void SolidityVectors()
    {
        string[] cases = System.Text.Encoding.ASCII.GetString(Check.ReadVerifiedData("LeanXmssSolidity.txt",
            "0978a41e577bec04da71679a50756055e28bbfae930b9ef53c1bef9ae94b40cd")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check.Equal(33, cases.Length);
        byte[] keys = new byte[cases.Length * LeanXmss.PublicKeySize];
        byte[] messages = new byte[cases.Length * LeanXmss.MessageSize];
        byte[] signatures = new byte[cases.Length * LeanXmss.SignatureSize];
        bool[] expected = new bool[cases.Length];
        for (int i = 0; i < cases.Length; i++)
        {
            string[] fields = cases[i].Split(' ');
            expected[i] = bool.Parse(fields[1]);
            byte[] pk = Check.FromHex(fields[2]), message = Check.FromHex(fields[3]), signature = Check.FromHex(fields[4]);
            Check.Equal(expected[i], LeanXmss.Verify(pk, message, signature), fields[0]);
            pk.CopyTo(keys, i * LeanXmss.PublicKeySize);
            message.CopyTo(messages, i * LeanXmss.MessageSize);
            signature.CopyTo(signatures, i * LeanXmss.SignatureSize);
        }
        bool[] results = expected.Select(v => !v).ToArray();
        foreach (byte[] input in new[] { keys, messages, signatures })
            Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(keys, messages, signatures,
                MemoryMarshal.Cast<byte, bool>(input.AsSpan(0, results.Length))), "results overlap an input");
        Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(keys, messages.AsSpan(0, LeanXmss.MessageSize),
            signatures, MemoryMarshal.Cast<byte, bool>(messages.AsSpan(0, results.Length)), 2), "results overlap the shared message");
        LeanXmss.VerifyBatch(keys, messages, signatures, results);
        for (int i = 0; i < cases.Length; i++)
            Check.Equal(expected[i], results[i], $"Solidity batch case {i}");
    }

    [Test]
    public void KnownAnswers()
    {
        // ethereum/lean-xmss 3b90ffe0, evm/xmss.py. Cross the 1,024-leaf cache boundary in both key generation modes.
        CheckKey(Seed, Message, 0, "821bbca4ed0efd18550461bc185a7b25b16d941d62f80c42a05a07d2486d5a4dee5161cb68981f8b",
            (0, "7de333bccc685cc15d6cc37dd7f310f261436d6358830f6c9e73ec265161aafc"));
        CheckKey(Seed, Message, 12, "4c98e1d7b4f3a71af334fac7e12628d25b3ea95fa3838766418ed1e133300399327f386e101f19de",
            (0, "6bb3e82385f8ab9d41ce4eefa412518aed75113a501b47acf053024ba08c9919"),
            (1023, "2d062424029cc42f3ce9fd78e60c098ddc322c1a42ec10f5033042ab1bb0a79d"),
            (1024, "2671eac34562ffcbb013bde627284b5251d04575d01867246bf30ab6c19a523f"),
            (2249, "0676a9878e0bb288d417ba7ee53d661ca3f9f346a745ea248a7d1b8246b4a925"),
            (3074, "b1406169582154131927fcc6c30d2766713dbe3bf790d113e39a52f2944dbe2b"),
            (4095, "f4cf5e79ae0f8d93571fd14a5fcd2c0227f630a68e661ba2df30a36555dbff95"));

        // Ethereum.LeanPq 0.26.0, last leaf of the 1,024th block.
        if (!TestOptions.Quick)
            CheckKey(Seed, Message, 20, "08a4cd31f8911e23345e848b7e9b0365fd955f3e4c0c0c30e20ad15f5c2f1771f4e99fc66cbbf068",
                (1048575, "878d945b61648e30ffecc1bdbebc2d930e1eb0919833ad0b4bb908023ded252f"));

        // ethereum/lean-xmss 3b90ffe0, formal/Tests/Spec.lean. Only test vectors reuse a seed across prunings.
        byte[] seed = Enumerable.Range(0x80, 32).Select(i => (byte)i).ToArray();
        CheckKey(seed, [], 0, "255db9e33e72e8089cb82d9296dda482e3f1b9f0871addc4c96f3ef8181d5d73ebcb99af86277dd3");
        CheckKey(seed, [], 1, "4ab7f8a8d1618a9c21d8cb9e10e5c2bb57d271c258c2ba91516bda6bc9329884730ec3efd8810670");
        CheckKey(seed, Check.FromHex("2122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243440002c260"),
            2, "4c1a7c5edb74460dfbabe25dc4b0c846959f05a0bc30d92237a971a89e6baeaa0cb07caaa0e1d23d",
            (3, "26679882ca669c586cc2a51c9bff96d53948c892075ee8ec8e12452dbdd87fcb"));
        CheckKey(seed, Enumerable.Range(0x21, 40).Select(i => (byte)i).ToArray(),
            10, "249b3f5c33cb7304617e77b817102e1ce1ee13220e61665e8237e574498b7d1612dcaaa81ca3b79e",
            (235, "74eb7b2f9246acb2a931bf9ed8e2e261b8d3dddc2bdd94cae2cb0c19038d0027"));
    }

    private static void CheckKey(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, int b,
        string expected, params (uint Index, string Hash)[] cases)
    {
        // Build the million-leaf key only once.
        ReadOnlySpan<int> workers = b == 20 ? [0] : [1, 0];
        foreach (int threads in workers)
        {
            using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(b, seed, firstUnusedIndex: 0, threads);
            Check.Equal(b, key.IndexBits);
            Check.Equal((uint)((1L << b) - 1), key.FinalIndex);
            Check.Equal(Check.FromHex(expected), key.PublicKey, "public key");
            foreach ((uint index, string hash) in cases)
            {
                byte[] signature = new byte[LeanXmss.SignatureSize + 1];
                signature[^1] = 73;
                message.CopyTo(signature.AsSpan(2));
                key.Sign(index, signature.AsSpan(2, message.Length), signature);
                Check.Equal((byte)73, signature[^1]);
                Check.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(signature.AsSpan(0, LeanXmss.SignatureSize))));
                Check.Equal(index, BinaryPrimitives.ReadUInt32BigEndian(signature));
                Check.True(LeanXmss.Verify(key.PublicKey, message, signature.AsSpan(0, LeanXmss.SignatureSize)));
            }
        }
    }

    [Test]
    public void InvalidInputs()
    {
        using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(0, Seed, firstUnusedIndex: 0);
        byte[] pk = key.PublicKey.ToArray(), signature = new byte[LeanXmss.SignatureSize];
        key.Sign(0, Message, signature);
        foreach (int length in new[] { 0, 32, 36, 39, 41 })
        {
            Check.True(!LeanXmss.Verify(new byte[length], Message, signature));
            Check.True(!LeanXmss.Verify(pk, new byte[length], signature));
            Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(new byte[length], Message, signature, new bool[1]));
            Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(pk, new byte[length], signature, new bool[1]));
        }
        foreach (int length in new[] { 0, 2263, 2265, 2404 })
        {
            Check.True(!LeanXmss.Verify(pk, Message, new byte[length]));
            Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(pk, Message, new byte[length], new bool[1]));
        }
        for (int i = 0; i < signature.Length; i++)
        {
            signature[i] ^= 1;
            Check.True(!LeanXmss.Verify(pk, Message, signature), $"changed signature byte {i}");
            signature[i] ^= 1;
        }

        // Valid paths and openings for digests with sums 159 and 161. Only the sum check rejects them.
        string[] wrongSums = System.Text.Encoding.ASCII.GetString(Check.ReadVerifiedData("LeanXmssWrongSums.txt",
            "36cc831036fd8fedf52a8c4a01b193c9f368ad0c9ee14c2ee428c06757bd4df8")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check.Equal(2, wrongSums.Length);
        foreach (string line in wrongSums)
        {
            byte[] wrong = Convert.FromHexString(line);
            Check.Equal(LeanXmss.SignatureSize, wrong.Length);
            Check.True(!LeanXmss.Verify(pk, Message, wrong));
            bool[] results = [true, false];
            LeanXmss.VerifyBatch([.. pk, .. pk], Message, [.. wrong, .. signature], results);
            Check.True(!results[0] && results[1]);
        }
    }

    [Test]
    public void State()
    {
        Check.Throws<ArgumentException>(() => LeanXmssPrivateKey.FromSeed(0, new byte[31], firstUnusedIndex: 0));
        // The invalid restore index stops construction even if the height check regresses.
        foreach (int b in new[] { -1, 33 })
        {
            ArgumentOutOfRangeException heightError = Check.Throws<ArgumentOutOfRangeException>(() => LeanXmssPrivateKey.FromSeed(b, Seed, -1));
            Check.True(heightError.ParamName == "b");
        }
        Check.Throws<ArgumentOutOfRangeException>(() => LeanXmssPrivateKey.FromSeed(3, Seed, -1));
        Check.Throws<ArgumentOutOfRangeException>(() => LeanXmssPrivateKey.FromSeed(3, Seed, 9));
        ArgumentOutOfRangeException error = Check.Throws<ArgumentOutOfRangeException>(() => LeanXmssPrivateKey.FromSeed(32, Seed, (1L << 32) + 1));
        Check.True(error.ParamName == "firstUnusedIndex", "b = 32 must accept the full tree height");
        using LeanXmssPrivateKey key = LeanXmssPrivateKey.GeneratePruned(3);
        byte[] seed = new byte[32], signature = new byte[LeanXmss.SignatureSize], again = new byte[LeanXmss.SignatureSize];
        key.ExportSeed(seed);
        Check.Throws<ArgumentOutOfRangeException>(() => key.Sign(uint.MaxValue, Message, signature));
        Check.Throws<ArgumentOutOfRangeException>(() => key.Sign(8, Message, signature));
        Check.Throws<ArgumentException>(() => key.Sign(6, new byte[39], signature));
        Check.Throws<ArgumentException>(() => key.Sign(6, Message, new byte[2263]));
        Check.Equal(-1L, key.LastIndex);
        key.Sign(6, Message, signature);
        key.Sign(6, Message, again);
        Check.Equal(signature, again);
        Check.Equal(6L, key.LastIndex);
        Check.Throws<InvalidOperationException>(() => key.Sign(6, new byte[40], signature));
        Check.Throws<InvalidOperationException>(() => key.Sign(5, Message, signature));
        using LeanXmssPrivateKey restored = LeanXmssPrivateKey.FromSeed(key.IndexBits, seed, key.LastIndex + 1);
        Check.Equal(key.PublicKey, restored.PublicKey);
        Check.Throws<InvalidOperationException>(() => restored.Sign(6, new byte[40], signature));
        restored.Sign(7, Message, signature);
        Check.True(LeanXmss.Verify(key.PublicKey, Message, signature));
        using LeanXmssPrivateKey exhausted = LeanXmssPrivateKey.FromSeed(restored.IndexBits, seed, restored.LastIndex + 1);
        Check.Throws<InvalidOperationException>(() => exhausted.Sign(7, new byte[40], signature));
        key.Dispose();
        Check.Throws<ObjectDisposedException>(() => key.Sign(7, Message, signature));
        Check.Throws<ObjectDisposedException>(() => key.ExportSeed(seed));

        using LeanXmssPrivateKey shared = LeanXmssPrivateKey.GeneratePruned(0);
        bool[] signed = new bool[2];
        Parallel.For(0, 2, i =>
        {
            try
            {
                shared.Sign(0, i == 0 ? Message : new byte[40], i == 0 ? signature : again);
                signed[i] = true;
            }
            catch (InvalidOperationException) { }
        });
        Check.True(signed[0] != signed[1], "exactly one message can use the leaf");
        Check.True(LeanXmss.Verify(shared.PublicKey, signed[0] ? Message : new byte[40], signed[0] ? signature : again));
    }
}
