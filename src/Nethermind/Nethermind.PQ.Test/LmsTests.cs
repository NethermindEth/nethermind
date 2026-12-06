using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nethermind.PQ.Lms;

/// <summary>Tests of LMS and HSS: the vectors of RFC 8554 appendix F, NIST ACVP vectors, BouncyCastle in both directions, failures.</summary>
internal static class LmsTests
{
    internal static void Run()
    {
        Parameters();
        RfcVectors();
        Acvp();
        LmsTestsBouncyCastle.Run();
        Failures();
        Exhaustion();
        State();
        Parallelism();
    }

    private static readonly LmsParameters[] Trees =
    [
        LmsParameters.Sha256M32H5, LmsParameters.Sha256M32H10, LmsParameters.Sha256M32H15, LmsParameters.Sha256M32H20, LmsParameters.Sha256M32H25,
        LmsParameters.Sha256M24H5, LmsParameters.Sha256M24H10, LmsParameters.Sha256M24H15, LmsParameters.Sha256M24H20, LmsParameters.Sha256M24H25,
    ];

    private static readonly LmotsParameters[] OneTimes =
    [
        LmotsParameters.Sha256N32W1, LmotsParameters.Sha256N32W2, LmotsParameters.Sha256N32W4, LmotsParameters.Sha256N32W8,
        LmotsParameters.Sha256N24W1, LmotsParameters.Sha256N24W2, LmotsParameters.Sha256N24W4, LmotsParameters.Sha256N24W8,
    ];

    private static string DataFile(string name, [CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "Data", name);

    /// <summary>
    /// NIST ACVP vectors (data file next to this source): key generation from seed and I (all of them), signature
    /// generation and verification samples, including the ones that must fail.
    /// </summary>
    private static void Acvp()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(DataFile("LmsAcvp.json")));
        JsonElement root = document.RootElement;
        int keys = 0, good = 0, bad = 0;
        foreach (JsonElement group in root.GetProperty("keyGen").EnumerateArray())
        {
            LmsParameters lms = Trees.Single(t => t.Name == group.GetProperty("lmsMode").GetString());
            LmotsParameters ots = OneTimes.Single(t => t.Name == group.GetProperty("lmOtsMode").GetString());
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                using LmsPrivateKey key = LmsPrivateKey.FromSeed(lms, ots, Check.FromHex(test.GetProperty("seed").GetString()!), Check.FromHex(test.GetProperty("i").GetString()!));
                Check.Equal(Check.FromHex(test.GetProperty("publicKey").GetString()!), key.PublicKey, $"ACVP key generation {lms.Name}/{ots.Name}");
                keys++;
            }
        }
        foreach (JsonElement group in root.GetProperty("sigGen").EnumerateArray())
        {
            byte[] publicKey = Check.FromHex(group.GetProperty("publicKey").GetString()!);
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                byte[] message = Check.FromHex(test.GetProperty("message").GetString()!), signature = Check.FromHex(test.GetProperty("signature").GetString()!);
                Check.True(LmsVerifier.Verify(publicKey, message, signature), "ACVP generated signature verifies");
                signature[signature.Length / 2] ^= 0x10;
                Check.True(!LmsVerifier.Verify(publicKey, message, signature), "ACVP generated signature, changed");
                good++;
            }
        }
        foreach (JsonElement group in root.GetProperty("sigVer").EnumerateArray())
        {
            byte[] publicKey = Check.FromHex(group.GetProperty("publicKey").GetString()!);
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                bool expected = test.GetProperty("testPassed").GetBoolean();
                bool actual = LmsVerifier.Verify(publicKey, Check.FromHex(test.GetProperty("message").GetString()!), Check.FromHex(test.GetProperty("signature").GetString()!));
                Check.True(expected == actual, $"ACVP verification ({test.GetProperty("reason").GetString()}) expected {expected}");
                if (expected) good++; else bad++;
            }
        }
        Check.True(keys >= 9 && good >= 16 && bad >= 8, "the ACVP sample was read");
    }

    /// <summary>p and ls of the one-time parameter sets against the table of RFC 8554 section 4.1 and SP 800-208.</summary>
    private static void Parameters()
    {
        (LmotsParameters Set, uint Type, int N, int W, int P, int Ls)[] expected =
        [
            (LmotsParameters.Sha256N32W1, 1, 32, 1, 265, 7), (LmotsParameters.Sha256N32W2, 2, 32, 2, 133, 6),
            (LmotsParameters.Sha256N32W4, 3, 32, 4, 67, 4), (LmotsParameters.Sha256N32W8, 4, 32, 8, 34, 0),
            (LmotsParameters.Sha256N24W1, 5, 24, 1, 200, 8), (LmotsParameters.Sha256N24W2, 6, 24, 2, 101, 6),
            (LmotsParameters.Sha256N24W4, 7, 24, 4, 51, 4), (LmotsParameters.Sha256N24W8, 8, 24, 8, 26, 0),
        ];
        foreach (var e in expected)
        {
            Check.Equal(e.Type, e.Set.TypeCode);
            Check.Equal(e.N, e.Set.N);
            Check.Equal(e.W, e.Set.W);
            Check.Equal(e.P, e.Set.P);
            Check.Equal(e.Ls, e.Set.Ls);
            Check.True(LmotsParameters.TryGet(e.Type, out LmotsParameters? found) && found == e.Set);
        }
        Check.True(!LmotsParameters.TryGet(0, out _) && !LmotsParameters.TryGet(9, out _));
        LmsParameters[] trees =
        [
            LmsParameters.Sha256M32H5, LmsParameters.Sha256M32H10, LmsParameters.Sha256M32H15, LmsParameters.Sha256M32H20, LmsParameters.Sha256M32H25,
            LmsParameters.Sha256M24H5, LmsParameters.Sha256M24H10, LmsParameters.Sha256M24H15, LmsParameters.Sha256M24H20, LmsParameters.Sha256M24H25,
        ];
        for (int i = 0; i < trees.Length; i++)
        {
            Check.Equal((uint)(5 + i), trees[i].TypeCode);
            Check.Equal(i < 5 ? 32 : 24, trees[i].M);
            Check.Equal(5 * (i % 5 + 1), trees[i].Height);
            Check.True(LmsParameters.TryGet(trees[i].TypeCode, out LmsParameters? found) && found == trees[i]);
        }
        Check.True(!LmsParameters.TryGet(4, out _) && !LmsParameters.TryGet(15, out _));
    }

    private static void RfcVectors()
    {
        // Test case 1 and 2 verify; the second also has the seeds, so keys and signatures are reproduced byte for byte.
        foreach ((string key, string message, string sig) in new[]
        {
            (LmsRfcVectors.Case1PublicKey, LmsRfcVectors.Case1Message, LmsRfcVectors.Case1Signature),
            (LmsRfcVectors.Case2PublicKey, LmsRfcVectors.Case2Message, LmsRfcVectors.Case2Signature),
        })
        {
            byte[] pk = Check.FromHex(key), m = Check.FromHex(message), s = Check.FromHex(sig);
            Check.True(HssVerifier.Verify(pk, m, s), "RFC 8554 appendix F signature verifies");
        }

        byte[] seed = Check.FromHex(LmsRfcVectors.Case2TopSeed), identifier = Check.FromHex(LmsRfcVectors.Case2TopIdentifier);
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8)];
        byte[] expectedSignature = Check.FromHex(LmsRfcVectors.Case2Signature);
        // The state of the key when the vector was made: leaf 3 of the top tree signed the second tree, whose leaf q signed the message.
        int bottomOffset = 4 + levels[0].SignatureLength + levels[1].Lms.PublicKeyLength;
        uint bottomQ = BinaryPrimitives.ReadUInt32BigEndian(expectedSignature.AsSpan(bottomOffset));
        byte[] state = new byte[2 + 8 * 2 + 4 * 2 + 16 + 32];
        state[0] = 1; state[1] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(2), levels[0].Lms.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(6), levels[0].Ots.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(10), levels[1].Lms.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(14), levels[1].Ots.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(18), 4);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(22), bottomQ);
        identifier.CopyTo(state.AsSpan(26));
        seed.CopyTo(state.AsSpan(42));
        using HssPrivateKey hss = HssPrivateKey.ImportState(state);
        Check.Equal(Check.FromHex(LmsRfcVectors.Case2PublicKey), hss.PublicKey, "public key of RFC test case 2 from its seed");
        byte[] signature = new byte[hss.SignatureLength];
        Check.Equal(expectedSignature.Length, hss.SignatureLength);
        hss.Sign(Check.FromHex(LmsRfcVectors.Case2Message), signature);
        Check.Equal(expectedSignature, signature, "signature of RFC test case 2 from its seed");
    }

    private static LmsPrivateKey Key(LmsParameters lms, LmotsParameters ots, string label, int dop = 1) =>
        LmsPrivateKey.FromSeed(lms, ots, Check.Bytes("seed " + label, ots.N), Check.Bytes("identifier " + label, 16), dop);

    /// <summary>A changed message, signature, public key or length is rejected; malformed input never throws.</summary>
    private static void Failures()
    {
        byte[] message = Check.Bytes("failure message", 100);
        foreach ((LmsParameters lms, LmotsParameters ots) in new[]
        {
            (LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), (LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4),
            (LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8), (LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W2),
        })
        {
            using LmsPrivateKey key = Key(lms, ots, lms.Name + ots.Name);
            using LmsPrivateKey other = Key(lms, ots, "other " + lms.Name + ots.Name);
            byte[] signature = new byte[key.SignatureLength];
            Check.Equal(signature.Length, key.Sign(message, signature));
            byte[] publicKey = key.PublicKey.ToArray();
            Check.True(LmsVerifier.Verify(publicKey, message, signature), "valid signature");
            Check.True(!LmsVerifier.Verify(publicKey, message.AsSpan(0, 99), signature), "shorter message");
            Check.True(!LmsVerifier.Verify(publicKey, [.. message, 0], signature), "longer message");
            byte[] changed = (byte[])message.Clone(); changed[0] ^= 1;
            Check.True(!LmsVerifier.Verify(publicKey, changed, signature), "changed message");
            Check.True(!LmsVerifier.Verify(publicKey, [], signature), "empty message");
            Check.True(!LmsVerifier.Verify(other.PublicKey, message, signature), "other key");
            // One changed byte at the start of each field and in the middle and at the end of the chain values and the path.
            int n = ots.N, otsStart = 4, cStart = 8, yStart = 8 + n, lmsTypeStart = 8 + n + ots.P * n, pathStart = lmsTypeStart + 4;
            foreach (int position in new[] { 0, 3, otsStart, otsStart + 3, cStart, cStart + n - 1, yStart, yStart + ots.P * n / 2, lmsTypeStart - 1, lmsTypeStart, lmsTypeStart + 3, pathStart, pathStart + n * lms.Height / 2, signature.Length - 1 })
            {
                byte[] bad = (byte[])signature.Clone();
                bad[position] ^= 0x01;
                Check.True(!LmsVerifier.Verify(publicKey, message, bad), $"signature changed at {position}");
            }
            // Wrong lengths.
            Check.True(!LmsVerifier.Verify(publicKey, message, signature.AsSpan(0, signature.Length - 1)), "short signature");
            Check.True(!LmsVerifier.Verify(publicKey, message, [.. signature, 0]), "long signature");
            Check.True(!LmsVerifier.Verify(publicKey, message, []), "empty signature");
            Check.True(!LmsVerifier.Verify(publicKey, message, signature.AsSpan(0, 7)), "tiny signature");
            // The public key: every byte matters; wrong length.
            for (int i = 0; i < publicKey.Length; i += 3)
            {
                byte[] bad = (byte[])publicKey.Clone();
                bad[i] ^= 0x80;
                Check.True(!LmsVerifier.Verify(bad, message, signature), $"public key changed at {i}");
            }
            Check.True(!LmsVerifier.Verify(publicKey.AsSpan(0, publicKey.Length - 1), message, signature), "short public key");
            Check.True(!LmsVerifier.Verify([.. publicKey, 0], message, signature), "long public key");
            Check.True(!LmsVerifier.Verify([], message, signature), "no public key");
            // The leaf number beyond the tree.
            byte[] beyond = (byte[])signature.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(beyond, 1u << lms.Height);
            Check.True(!LmsVerifier.Verify(publicKey, message, beyond), "leaf number beyond the tree");
            // A signature of another leaf number does not verify either.
            BinaryPrimitives.WriteUInt32BigEndian(beyond, BinaryPrimitives.ReadUInt32BigEndian(signature) ^ 1);
            Check.True(!LmsVerifier.Verify(publicKey, message, beyond), "other leaf number");
        }

        // HSS: levels, Nspk, the signed public keys.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, Check.Bytes("hss failure seed", 32), Check.Bytes("hss failure id", 16));
        byte[] hssSignature = new byte[hss.SignatureLength];
        hss.Sign(message, hssSignature);
        byte[] hssKey = hss.PublicKey.ToArray();
        Check.True(HssVerifier.Verify(hssKey, message, hssSignature), "valid HSS signature");
        Check.True(!HssVerifier.Verify(hssKey, message.AsSpan(1), hssSignature), "HSS: changed message");
        for (int position = 0; position < hssSignature.Length; position += 97)
        {
            byte[] bad = (byte[])hssSignature.Clone();
            bad[position] ^= 0x04;
            Check.True(!HssVerifier.Verify(hssKey, message, bad), $"HSS signature changed at {position}");
        }
        byte[] lastByte = (byte[])hssSignature.Clone();
        lastByte[^1] ^= 1;
        Check.True(!HssVerifier.Verify(hssKey, message, lastByte), "HSS signature changed at the end");
        for (int position = 0; position < hssKey.Length; position += 5)
        {
            byte[] bad = (byte[])hssKey.Clone();
            bad[position] ^= 0x20;
            Check.True(!HssVerifier.Verify(bad, message, hssSignature), $"HSS public key changed at {position}");
        }
        Check.True(!HssVerifier.Verify(hssKey, message, hssSignature.AsSpan(0, hssSignature.Length - 1)), "HSS: short signature");
        Check.True(!HssVerifier.Verify(hssKey, message, [.. hssSignature, 0]), "HSS: long signature");
        Check.True(!HssVerifier.Verify(hssKey, message, []) && !HssVerifier.Verify([], message, hssSignature), "HSS: empty input");
        byte[] twoLevels = (byte[])hssKey.Clone();
        twoLevels[3] = 2;
        Check.True(!HssVerifier.Verify(twoLevels, message, hssSignature), "HSS: wrong number of levels in the key");
        byte[] zeroLevels = (byte[])hssKey.Clone();
        zeroLevels[3] = 0;
        Check.True(!HssVerifier.Verify(zeroLevels, message, hssSignature), "HSS: no levels");
        byte[] nine = (byte[])hssKey.Clone();
        nine[3] = 9;
        Check.True(!HssVerifier.Verify(nine, message, hssSignature), "HSS: nine levels");
        // An LMS public key and signature are not an HSS one.
        using LmsPrivateKey plain = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, "plain");
        byte[] plainSignature = new byte[plain.SignatureLength];
        plain.Sign(message, plainSignature);
        Check.True(!HssVerifier.Verify(plain.PublicKey, message, plainSignature), "an LMS signature is no HSS signature");
        Check.True(!LmsVerifier.Verify(hssKey, message, hssSignature), "an HSS signature is no LMS signature");

        // Arguments of the key classes.
        Check.Throws<ArgumentException>(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N24W4, new byte[24], new byte[16]), "tree and one-time sizes differ");
        Check.Throws<ArgumentException>(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[31], new byte[16]), "short seed");
        Check.Throws<ArgumentException>(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[15]), "short identifier");
        // Zero or fewer threads mean all processors, and give the same key.
        using (LmsPrivateKey oneThread = LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[16], 1))
        foreach (int threads in new[] { 0, -1, -7 })
        {
            using LmsPrivateKey all = LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[16], threads);
            Check.Equal(oneThread.PublicKey, all.PublicKey, $"{threads} threads");
        }
        Check.Throws<ArgumentException>(() => plain.Sign(message, new byte[plain.SignatureLength - 1]), "short signature buffer");
        Check.Throws<ArgumentException>(() => HssPrivateKey.FromSeed([], new byte[32], new byte[16]), "no levels");
        Check.Throws<ArgumentException>(() => HssPrivateKey.FromSeed(new LmsLevel[9].Select(_ => levels[0]).ToArray(), new byte[32], new byte[16]), "nine levels");
        Check.Throws<ArgumentException>(() => hss.Sign(message, new byte[hss.SignatureLength - 1]), "HSS: short signature buffer");
        LmsPrivateKey disposed = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, "disposed");
        disposed.Dispose();
        Check.Throws<ObjectDisposedException>(() => disposed.Sign(message, new byte[disposed.SignatureLength]), "signing after Dispose");
        Check.Throws<ArgumentException>(() => LmsPrivateKey.ImportState(new byte[5]), "state too short");
        Check.Throws<ArgumentException>(() => HssPrivateKey.ImportState(new byte[5]), "HSS state too short");
    }

    /// <summary>All one-time keys are used exactly once; signing after the last one throws and changes nothing.</summary>
    private static void Exhaustion()
    {
        byte[] message = Check.Bytes("exhaustion", 33);
        using (LmsPrivateKey key = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, "exhaustion"))
        {
            Check.Equal(32UL, key.RemainingSignatures);
            byte[] signature = new byte[key.SignatureLength];
            HashSet<uint> used = [];
            for (int i = 0; i < 32; i++)
            {
                Check.Equal((uint)i, key.NextIndex);
                key.Sign(message, signature);
                uint q = BinaryPrimitives.ReadUInt32BigEndian(signature);
                Check.True(used.Add(q) && q == i, "each index once, in order");
                Check.True(LmsVerifier.Verify(key.PublicKey, message, signature));
                Check.Equal((ulong)(31 - i), key.RemainingSignatures);
            }
            byte[] before = key.ExportState();
            byte[] untouched = new byte[key.SignatureLength];
            Check.Throws<InvalidOperationException>(() => key.Sign(message, untouched), "signing after the last index");
            Check.Throws<InvalidOperationException>(() => key.Sign(message, untouched), "signing after the last index, again");
            Check.True(untouched.All(b => b == 0), "nothing is written when signing fails");
            Check.Equal(before, key.ExportState(), "the state does not change");
            Check.Equal(0UL, key.RemainingSignatures);
        }

        // Threads cannot make an index used twice.
        using (LmsPrivateKey key = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, "concurrent"))
        {
            uint[] indices = new uint[32];
            int failures = 0;
            Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                byte[] signature = new byte[key.SignatureLength];
                try
                {
                    key.Sign(message, signature);
                    indices[BinaryPrimitives.ReadUInt32BigEndian(signature)]++;
                }
                catch (InvalidOperationException) { Interlocked.Increment(ref failures); }
            });
            Check.True(indices.All(c => c == 1), "forty concurrent signatures with 32 keys use every index once");
            Check.Equal(8, failures);
        }

        // HSS with two levels of 32: 1024 signatures, the trees roll over, then the key is empty.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, Check.Bytes("hss exhaustion seed", 32), Check.Bytes("hss exhaustion id", 16));
        Check.Equal(1024UL, hss.RemainingSignatures);
        byte[] hssSignature = new byte[hss.SignatureLength];
        HashSet<string> seen = [];
        int pubOffset = 4 + levels[0].SignatureLength;
        for (int i = 0; i < 1024; i++)
        {
            hss.Sign(message, hssSignature);
            Check.True(HssVerifier.Verify(hss.PublicKey, message, hssSignature), $"HSS signature {i}");
            uint top = BinaryPrimitives.ReadUInt32BigEndian(hssSignature.AsSpan(4));
            uint bottom = BinaryPrimitives.ReadUInt32BigEndian(hssSignature.AsSpan(pubOffset + levels[1].Lms.PublicKeyLength));
            Check.True(top == i / 32 && bottom == i % 32, "the leaf of each tree in order");
            Check.True(seen.Add($"{top}/{bottom}"));
            Check.Equal((ulong)(1023 - i), hss.RemainingSignatures);
        }
        byte[] hssBefore = hss.ExportState();
        Check.Throws<InvalidOperationException>(() => hss.Sign(message, hssSignature), "HSS: signing after the last index");
        Check.Equal(hssBefore, hss.ExportState(), "HSS: the state does not change");
    }

    /// <summary>Exported and re-imported state continues at the right index, with and without the tree.</summary>
    private static void State()
    {
        byte[] message = Check.Bytes("state", 10);
        using (LmsPrivateKey key = Key(LmsParameters.Sha256M24H10, LmotsParameters.Sha256N24W4, "state"))
        {
            byte[] signature = new byte[key.SignatureLength];
            for (int i = 0; i < 5; i++) key.Sign(message, signature);
            foreach (bool withTree in new[] { false, true })
            {
                byte[] state = key.ExportState(withTree);
                Check.Equal(key.StateLength(withTree), state.Length);
                using LmsPrivateKey restored = LmsPrivateKey.ImportState(state);
                Check.Equal(5U, restored.NextIndex);
                Check.Equal(key.PublicKey, restored.PublicKey);
                Check.Equal(key.RemainingSignatures, restored.RemainingSignatures);
                byte[] again = new byte[key.SignatureLength];
                restored.Sign(message, again);
                Check.Equal(5U, BinaryPrimitives.ReadUInt32BigEndian(again));
                Check.True(LmsVerifier.Verify(key.PublicKey, message, again));
                // Signatures are deterministic: the original gives the same bytes at the same index.
                using LmsPrivateKey copy = LmsPrivateKey.ImportState(state);
                byte[] fromCopy = new byte[key.SignatureLength];
                copy.Sign(message, fromCopy);
                Check.Equal(again, fromCopy);
                Check.Equal(6U, restored.NextIndex);
                // Damaged states are refused.
                Check.Throws<ArgumentException>(() => LmsPrivateKey.ImportState(state.AsSpan(0, state.Length - 1)), "short state");
                byte[] bad = (byte[])state.Clone();
                bad[0] = 9;
                Check.Throws<ArgumentException>(() => LmsPrivateKey.ImportState(bad), "unknown version");
                bad = (byte[])state.Clone();
                BinaryPrimitives.WriteUInt32BigEndian(bad.AsSpan(10), (1u << 10) + 1);
                Check.Throws<ArgumentException>(() => LmsPrivateKey.ImportState(bad), "index beyond the tree");
            }
            byte[] next = new byte[key.SignatureLength];
            key.Sign(message, next);
            Check.Equal(5U, BinaryPrimitives.ReadUInt32BigEndian(next));
        }

        // A key at its last index continues for one signature, and an exhausted key stays exhausted after import.
        using (LmsPrivateKey key = LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, Check.Bytes("last", 32), Check.Bytes("last id", 16), 1, 31))
        {
            using LmsPrivateKey restored = LmsPrivateKey.ImportState(key.ExportState());
            byte[] signature = new byte[key.SignatureLength];
            restored.Sign(message, signature);
            Check.Equal(31U, BinaryPrimitives.ReadUInt32BigEndian(signature));
            Check.True(LmsVerifier.Verify(key.PublicKey, message, signature));
            using LmsPrivateKey spent = LmsPrivateKey.ImportState(restored.ExportState());
            Check.Equal(0UL, spent.RemainingSignatures);
            Check.Throws<InvalidOperationException>(() => spent.Sign(message, signature), "an imported exhausted key");
        }

        // HSS: state across a tree boundary.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, Check.Bytes("hss state seed", 32), Check.Bytes("hss state id", 16));
        byte[] hssSignature = new byte[hss.SignatureLength];
        foreach (int count in new[] { 1, 31, 1, 1, 70 })
        {
            for (int i = 0; i < count; i++) hss.Sign(message, hssSignature);
            byte[] state = hss.ExportState();
            Check.Equal(hss.StateLength, state.Length);
            using HssPrivateKey restored = HssPrivateKey.ImportState(state);
            Check.Equal(hss.PublicKey, restored.PublicKey);
            Check.Equal(hss.RemainingSignatures, restored.RemainingSignatures);
            byte[] fromRestored = new byte[hss.SignatureLength], fromOriginal = new byte[hss.SignatureLength];
            restored.Sign(message, fromRestored);
            hss.Sign(message, fromOriginal);
            Check.Equal(fromOriginal, fromRestored, "imported HSS state continues with the same signature");
            Check.True(HssVerifier.Verify(hss.PublicKey, message, fromRestored));
            Check.Equal(hss.RemainingSignatures, restored.RemainingSignatures);
        }
        Check.Throws<ArgumentException>(() => HssPrivateKey.ImportState(hss.ExportState().AsSpan(0, hss.StateLength - 1)), "HSS: short state");
    }

    /// <summary>The number of threads changes nothing; the partly stored tree of height 25 gives the same paths.</summary>
    private static void Parallelism()
    {
        byte[] message = Check.Bytes("parallel", 5);
        foreach ((LmsParameters lms, LmotsParameters ots) in new[] { (LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W2), (LmsParameters.Sha256M24H15, LmotsParameters.Sha256N24W1) })
        {
            using LmsPrivateKey one = Key(lms, ots, "parallel " + lms.Name);
            foreach (int threads in new[] { 2, 3, -1, 0 })
            {
                using LmsPrivateKey many = Key(lms, ots, "parallel " + lms.Name, threads);
                Check.Equal(one.PublicKey, many.PublicKey, $"{threads} threads");
                Check.Equal(one.ExportState(true), many.ExportState(true), $"same tree with {threads} threads");
            }
        }

        // Trees that keep only the upper levels (what height 25 does) give the same root and paths as the whole tree.
        LmsParameters tall = LmsParameters.Sha256M32H10;
        LmotsParameters ots2 = LmotsParameters.Sha256N32W1;
        LmsKeyMaterial material = new(tall, ots2, Check.Bytes("cache id", 16), Check.Bytes("cache seed", 32));
        LmsTree whole = LmsTree.Build(material, 1, 0);
        foreach (int cacheHeight in new[] { 1, 4, 5, 9 })
        {
            LmsTree part = LmsTree.Build(material, 2, cacheHeight);
            Check.Equal(whole.Root, part.Root, $"root with cache height {cacheHeight}");
            Check.True(part.StoredBytes < whole.StoredBytes);
            byte[] a = new byte[10 * 32], b = new byte[10 * 32];
            foreach (uint q in new uint[] { 0, 1, 5, 31, 32, 517, 1023 })
            {
                whole.AuthPath(material, q, a);
                part.AuthPath(material, q, b);
                Check.Equal(a, b, $"path of leaf {q} with cache height {cacheHeight}");
            }
        }
        // A subtree of height 25 stores 64 MiB and the lowest five levels are recomputed.
        Check.Equal(5, LmsTree.DefaultCacheHeight(25));
        Check.Equal(0, LmsTree.DefaultCacheHeight(20));

        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey h1 = HssPrivateKey.FromSeed(levels, Check.Bytes("hss par", 32), Check.Bytes("hss par id", 16), 1);
        using HssPrivateKey h4 = HssPrivateKey.FromSeed(levels, Check.Bytes("hss par", 32), Check.Bytes("hss par id", 16), 4);
        Check.Equal(h1.PublicKey, h4.PublicKey);
        byte[] s1 = new byte[h1.SignatureLength], s4 = new byte[h1.SignatureLength];
        for (int i = 0; i < 40; i++) { h1.Sign(message, s1); h4.Sign(message, s4); Check.Equal(s1, s4); }
    }
}
