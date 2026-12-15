using System.Buffers.Binary;
using Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>
/// leanXMSS against the reference implementation in LeanXmssReference.cs, which was written from the text of the
/// specification by someone who did not see the library's code, with the Keccak of BouncyCastle.
/// </summary>
internal static class LeanXmssTests
{
    internal static void Run()
    {
        // A complete key and signature that the reference produced on its own.
        Dictionary<string, string> vector = Check.DataFields("LeanXmssVector1.txt");
        byte[] seed = Check.FromHex(vector["seed"]), message = Check.FromHex(vector["message"]);
        byte[] expectedKey = Check.FromHex(vector["public_key"]), expectedSignature = Check.FromHex(vector["signature"]);
        uint index = Convert.ToUInt32(vector["index"], 16);
        byte[] signature = new byte[LeanXmss.SignatureSize];
        using (LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(seed, 0, 0))
        {
            Check.Equal(expectedKey, key.PublicKey, "public key of the reference vector");
            Check.True(LeanXmss.Verify(expectedKey, message, expectedSignature), "the reference's signature verifies");
            key.Sign(index, message, signature, 0);
            Check.Equal(expectedSignature, signature, "signature of the reference vector");
            Check.Equal(index, (uint)key.LastIndex, "last index");

            // The key does not go back, and does not sign a second message with the same index.
            byte[] again = new byte[LeanXmss.SignatureSize];
            key.Sign(index, message, again);
            Check.Equal(signature, again, "the same message again gives the same signature");
            Check.Throws<InvalidOperationException>(() => key.Sign(index, new byte[32], again), "a second message with one index");
            Check.Throws<InvalidOperationException>(() => key.Sign(index - 1, message, again), "a lower index");
            Check.Throws<ArgumentException>(() => key.Sign(index + 1, new byte[31], again), "a short message");
        }

        // Every changed byte makes the signature fail; so does a wrong length, message or key.
        for (int i = 0; i < signature.Length; i += i < 40 ? 1 : 7)
        {
            byte[] changed = (byte[])signature.Clone();
            changed[i] ^= (byte)(1 << (i & 7));
            Check.True(!LeanXmss.Verify(expectedKey, message, changed), $"changed signature byte {i}");
            Check.True(!LeanXmssReference.Verify(expectedKey, message, changed), $"changed signature byte {i}, reference");
        }
        for (int i = 0; i < 32; i++)
        {
            byte[] changed = (byte[])message.Clone();
            changed[i] ^= 0x80;
            Check.True(!LeanXmss.Verify(expectedKey, changed, signature), $"changed message byte {i}");
            changed = (byte[])expectedKey.Clone();
            changed[i] ^= 1;
            Check.True(!LeanXmss.Verify(changed, message, signature), $"changed public key byte {i}");
        }
        Check.True(!LeanXmss.Verify(expectedKey, message, signature.AsSpan(0, signature.Length - 1)), "short signature");
        Check.True(!LeanXmss.Verify(expectedKey, message, new byte[signature.Length + 1]), "long signature");
        Check.Throws<ArgumentException>(() => LeanXmss.Verify(new byte[31], message, signature), "short public key");
        foreach (int length in new[] { 33, 36 })
        {
            byte[] suffix = new byte[length - 32];
            Check.Throws<ArgumentException>(() => LeanXmss.Verify([.. expectedKey, .. suffix], message, signature), $"{length}-byte public key");
            Check.Throws<ArgumentException>(() => LeanXmss.Verify(expectedKey, [.. message, .. suffix], signature), $"{length}-byte message");
        }

        // Keys and signatures of the Rust reference implementation (leanVM, crates/lean_xmss at commit 324c10bd,
        // the last one with two layers), written by benchmarks/native/leanxmss_bench.rs: the first index, an index
        // in the fourth bottom tree, and the last index of another key.
        for (int n = 1; n <= 3; n++)
        {
            Dictionary<string, string> rust = Check.DataFields($"LeanXmssRustVector{n}.txt");
            byte[] rustSeed = Check.FromHex(rust["seed"]), rustMessage = Check.FromHex(rust["message"]);
            byte[] rustKey = Check.FromHex(rust["public_key"]), rustSignature = Check.FromHex(rust["signature"]);
            using LeanXmssPrivateKey key = LeanXmssPrivateKey.FromSeed(rustSeed, 0, 0);
            Check.Equal(rustKey, key.PublicKey, $"public key of Rust vector {n}");
            Check.True(LeanXmss.Verify(rustKey, rustMessage, rustSignature), $"the signature of Rust vector {n} verifies");
            byte[] made = new byte[LeanXmss.SignatureSize];
            key.Sign(Convert.ToUInt32(rust["index"], 16), rustMessage, made, 0);
            Check.Equal(rustSignature, made, $"signature of Rust vector {n}");
            rustSignature[4 + 16 * n] ^= 1;
            Check.True(!LeanXmss.Verify(rustKey, rustMessage, rustSignature), $"Rust vector {n} with a changed byte");
        }

        // Many signatures at once give the same answers as one by one, for every count and with bad ones mixed in.
        {
            const int Most = 19;
            byte[] allKeys = new byte[32 * Most], allMessages = new byte[32 * Most], allSignatures = new byte[LeanXmss.SignatureSize * Most];
            using LeanXmssPrivateKey first = LeanXmssPrivateKey.FromSeed(Check.Bytes("leanXMSS batch seed 0", 32), 0, 0), second = LeanXmssPrivateKey.FromSeed(Check.Bytes("leanXMSS batch seed 1", 32), 0, 0);
            for (int n = 0; n < Most; n++)
            {
                LeanXmssPrivateKey signer = n % 3 == 0 ? second : first;
                signer.PublicKey.CopyTo(allKeys.AsSpan(32 * n));
                Check.Bytes($"leanXMSS batch message {n}", 32).CopyTo(allMessages, 32 * n);
                signer.Sign((uint)(70000 + 3 * n), allMessages.AsSpan(32 * n, 32), allSignatures.AsSpan(LeanXmss.SignatureSize * n), 0);
            }
            Random random = new(77);
            for (int round = 0; round < 40; round++)
            {
                int count = 1 + round % Most;
                byte[] keysCopy = (byte[])allKeys.Clone(), messagesCopy = (byte[])allMessages.Clone(), signaturesCopy = (byte[])allSignatures.Clone();
                for (int damage = round % 4; damage > 0; damage--)
                {
                    int victim = random.Next(count);
                    switch (random.Next(3))
                    {
                        case 0: signaturesCopy[LeanXmss.SignatureSize * victim + random.Next(LeanXmss.SignatureSize)] ^= 0x10; break;
                        case 1: messagesCopy[32 * victim + random.Next(32)] ^= 0x01; break;
                        default: keysCopy[32 * victim + random.Next(32)] ^= 0x40; break;
                    }
                }
                bool[] results = new bool[count], threaded = new bool[count];
                LeanXmss.VerifyBatch(keysCopy.AsSpan(0, 32 * count), messagesCopy.AsSpan(0, 32 * count), signaturesCopy.AsSpan(0, LeanXmss.SignatureSize * count), results);
                LeanXmss.VerifyBatch(keysCopy.AsSpan(0, 32 * count), messagesCopy.AsSpan(0, 32 * count), signaturesCopy.AsSpan(0, LeanXmss.SignatureSize * count), threaded, 0);
                for (int n = 0; n < count; n++)
                {
                    bool single = LeanXmss.Verify(keysCopy.AsSpan(32 * n, 32), messagesCopy.AsSpan(32 * n, 32), signaturesCopy.AsSpan(LeanXmss.SignatureSize * n, LeanXmss.SignatureSize));
                    Check.True(single == results[n], $"batch of {count}, entry {n}");
                    Check.True(single == threaded[n], $"threaded batch of {count}, entry {n}");
                    if (round % 4 == 0) Check.True(single, "an untouched signature is valid");
                }
            }
            // One message signed by all.
            byte[] sharedMessage = Check.Bytes("leanXMSS shared message", 32);
            using LeanXmssPrivateKey third = LeanXmssPrivateKey.FromSeed(Check.Bytes("leanXMSS batch seed 2", 32), 0, 0);
            first.Sign(200000, sharedMessage, allSignatures, 0);
            second.Sign(200000, sharedMessage, allSignatures.AsSpan(LeanXmss.SignatureSize), 0);
            third.Sign(200000, sharedMessage, allSignatures.AsSpan(2 * LeanXmss.SignatureSize), 0);
            first.PublicKey.CopyTo(allKeys.AsSpan(0));
            second.PublicKey.CopyTo(allKeys.AsSpan(32));
            third.PublicKey.CopyTo(allKeys.AsSpan(64));
            bool[] three = new bool[3];
            LeanXmss.VerifyBatch(allKeys.AsSpan(0, 96), sharedMessage, allSignatures.AsSpan(0, 3 * LeanXmss.SignatureSize), three);
            Check.True(three[0] && three[1] && three[2], "one message signed by three keys");
            Check.Throws<ArgumentException>(() => LeanXmss.VerifyBatch(new byte[64], new byte[64], new byte[LeanXmss.SignatureSize], new bool[2]), "lengths that do not fit");
        }

        // Other keys: the reference verifies what the library signs, in several bottom trees, and the parts that
        // verification cannot see (which randomizer, which secret chain values) are the reference's own.
        int keys = TestOptions.Quick ? 1 : 2;
        for (int k = 0; k < keys; k++)
        {
            seed = Check.Bytes($"leanXMSS test seed {k}", 32);
            using LeanXmssPrivateKey one = LeanXmssPrivateKey.FromSeed(seed, 0, 1), many = LeanXmssPrivateKey.FromSeed(seed, 0, 0);
            Check.Equal(one.PublicKey, many.PublicKey, "the public key does not depend on the number of threads");
            LeanXmssReference.ExpandSeed(seed, out _, out byte[] p);
            Check.Equal(p, one.PublicKey[16..], "public parameter");
            byte[] exported = new byte[32];
            one.ExportSeed(exported);
            Check.Equal(seed, exported, "exported seed");

            uint[] indices = k == 0 ? [0, 1, 65535, 65536, 0x00030007, 0xFFFFFFFF] : [0x12345678, 0x1234FFFF, 0x9ABC0000];
            byte[] threaded = new byte[LeanXmss.SignatureSize];
            for (int n = 0; n < indices.Length; n++)
            {
                message = Check.Bytes($"leanXMSS test message {k} {n}", 32);
                many.Sign(indices[n], message, signature, 0);
                Check.True(LeanXmss.Verify(many.PublicKey, message, signature), $"key {k}, index {indices[n]:x8} verifies");
                Check.True(LeanXmssReference.Verify(many.PublicKey.ToArray(), message, signature), $"key {k}, index {indices[n]:x8} verifies in the reference");
                Check.Equal(indices[n], BinaryPrimitives.ReadUInt32LittleEndian(signature), "index in the signature");

                // The sibling of the leaf and a node four levels up, from the reference's own tree walk.
                ulong sibling = indices[n] ^ 1UL;
                Check.Equal(LeanXmssReference.Leaf(seed, 0, sibling), signature.AsSpan(4 + 16 * 59, 16), "first path node is the neighbouring leaf");
                Check.Equal(LeanXmssReference.Node(seed, 0, 4, (indices[n] >> 4) ^ 1UL), signature.AsSpan(4 + 16 * (59 + 4), 16), "fifth path node");
                ulong topKey = indices[n] >> 16;
                Check.Equal(LeanXmssReference.Leaf(seed, 1, topKey ^ 1UL), signature.AsSpan(4 + 1200 + 16 * 59, 16), "first path node of the top layer");

                if (n == 4 && k == 0 && !TestOptions.Quick)
                {
                    // The top layer signs the root of the bottom tree; take that root from the reference too.
                    byte[] root = LeanXmssReference.BottomRoot(seed, topKey);
                    byte[]? top = LeanXmssReference.OneTimeSignature(seed, 1, topKey, root, out _);
                    Check.Equal(top, signature.AsSpan(4 + 1200, 16 * 59), "one-time signature of the top layer");
                }
                if (n < 2 && !TestOptions.Quick)
                {
                    // The reference searches the randomizer itself and derives the revealed chain values itself.
                    byte[]? bottom = LeanXmssReference.OneTimeSignature(seed, 0, indices[n], message, out _);
                    Check.Equal(bottom, signature.AsSpan(4, 16 * 59), "one-time signature of the bottom layer");
                    one.Sign(indices[n], message, threaded, 1);
                    Check.Equal(signature, threaded, "the signature does not depend on the number of threads");
                }
            }
        }
    }
}
