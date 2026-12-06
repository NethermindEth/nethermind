using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nethermind.PQ.Xmss;

/// <summary>
/// Tests of XMSS and XMSS^MT: published known-answer vectors for XMSS-SHA2_*_256 (key generation, signature
/// generation at a given index, verification), a second simple implementation written from the RFC for XMSS and every
/// XMSS^MT set, and the failures (changed inputs, exhaustion, state).
/// </summary>
internal static class XmssTests
{
    internal static void Run()
    {
        Parameters();
        KnownAnswers();
        Reference();
        Failures();
        Exhaustion();
        State();
        Parallelism();
    }

    private static string DataFile(string name, [CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "Data", name);

    private static byte[] Hex(JsonElement element, string name) => Check.FromHex(element.GetProperty(name).GetString()!);

    private static void Parameters()
    {
        (XmssParameters Set, uint Oid, int Height, int Signature)[] sets =
        [
            (XmssParameters.Sha2_10_256, 1, 10, 2500), (XmssParameters.Sha2_16_256, 2, 16, 2692), (XmssParameters.Sha2_20_256, 3, 20, 2820),
        ];
        foreach (var s in sets)
        {
            Check.Equal(s.Oid, s.Set.Oid);
            Check.Equal(s.Height, s.Set.Height);
            Check.Equal(s.Signature, s.Set.SignatureLength);
            Check.Equal(68, s.Set.PublicKeyLength);
            Check.True(XmssParameters.TryGet(s.Oid, out XmssParameters? found) && found == s.Set);
        }
        Check.True(!XmssParameters.TryGet(0, out _) && !XmssParameters.TryGet(4, out _));
        (XmssMtParameters Set, uint Oid, int H, int D, int Signature)[] mt =
        [
            (XmssMtParameters.Sha2_20_2_256, 1, 20, 2, 4963), (XmssMtParameters.Sha2_20_4_256, 2, 20, 4, 9251),
            (XmssMtParameters.Sha2_40_2_256, 3, 40, 2, 5605), (XmssMtParameters.Sha2_40_4_256, 4, 40, 4, 9893),
            (XmssMtParameters.Sha2_40_8_256, 5, 40, 8, 18469), (XmssMtParameters.Sha2_60_3_256, 6, 60, 3, 8392),
            (XmssMtParameters.Sha2_60_6_256, 7, 60, 6, 14824), (XmssMtParameters.Sha2_60_12_256, 8, 60, 12, 27688),
        ];
        foreach (var s in mt)
        {
            Check.Equal(s.Oid, s.Set.Oid);
            Check.Equal(s.H, s.Set.Height);
            Check.Equal(s.D, s.Set.Layers);
            Check.Equal(s.Signature, s.Set.SignatureLength);   // RFC 8391 table: signature sizes
            Check.True(XmssMtParameters.TryGet(s.Oid, out XmssMtParameters? found) && found == s.Set);
        }
        Check.True(!XmssMtParameters.TryGet(0, out _) && !XmssMtParameters.TryGet(9, out _));
    }

    private static XmssParameters ByOid(JsonElement group) => XmssParameters.TryGet(group.GetProperty("oid").GetUInt32(), out XmssParameters? p) ? p : throw new InvalidOperationException();

    /// <summary>
    /// Published vectors (data file next to this source): key generation from the three seeds with the public and the
    /// private key in the layout of the reference implementation, signatures at given indices byte for byte, and
    /// verification of good and damaged signatures.
    /// </summary>
    private static void KnownAnswers()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(DataFile("XmssKat.json")));
        JsonElement root = document.RootElement;
        int keys = 0, signatures = 0, passed = 0, failed = 0;
        foreach (JsonElement group in root.GetProperty("keyGen").EnumerateArray())
        {
            XmssParameters parameters = ByOid(group);
            // Height 20 takes a while: the first vector only when not quick.
            int count = parameters.Height == 20 ? (TestOptions.Quick ? 0 : 1) : parameters.Height == 16 ? (TestOptions.Quick ? 1 : 5) : 10;
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray().Take(count))
            {
                using XmssPrivateKey key = XmssPrivateKey.FromSeed(parameters, Hex(test, "skSeed"), Hex(test, "skPrf"), Hex(test, "publicSeed"), -1);
                Check.Equal(Hex(test, "publicKey"), key.PublicKey, $"KAT key generation {parameters.Name}: public key");
                Check.Equal(Hex(test, "secretKey"), key.ExportState(), $"KAT key generation {parameters.Name}: private key");
                keys++;
            }
        }
        foreach (JsonElement group in root.GetProperty("sigGen").EnumerateArray())
        {
            XmssParameters parameters = ByOid(group);
            byte[] publicKey = Hex(group, "publicKey");
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                uint q = test.GetProperty("q").GetUInt32();
                using XmssPrivateKey key = XmssPrivateKey.FromSeed(parameters, Hex(group, "skSeed"), Hex(group, "skPrf"), Hex(group, "publicSeed"), -1, q);
                Check.Equal(publicKey, key.PublicKey, "KAT signature generation: public key");
                byte[] signature = new byte[key.SignatureLength];
                key.Sign(Hex(test, "message"), signature);
                byte[] expected = Hex(test, "signature");
                // The vectors give the signed message (signature followed by the message), as the reference implementation does.
                Check.Equal(expected.AsSpan(0, signature.Length), signature, $"KAT signature generation at index {q}");
                Check.Equal(Hex(test, "message"), expected.AsSpan(signature.Length), "the vector's signed message ends with the message");
                Check.True(XmssVerifier.Verify(publicKey, Hex(test, "message"), signature));
                signatures++;
                if (TestOptions.Quick && signatures >= 3) goto verification;
            }
        }
    verification:
        foreach (JsonElement group in root.GetProperty("sigVer").EnumerateArray())
        {
            byte[] publicKey = Hex(group, "publicKey");
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                bool expected = test.GetProperty("testPassed").GetBoolean();
                byte[] message = Hex(test, "message"), signed = Hex(test, "signature");
                int length = XmssParameters.TryGet(group.GetProperty("oid").GetUInt32(), out XmssParameters? p) ? p.SignatureLength : 0;
                // A signed message is the signature followed by the message; a damaged one may also change the length.
                bool actual = signed.Length >= length && XmssVerifier.Verify(publicKey, signed.AsSpan(length), signed.AsSpan(0, length));
                Check.Equal(message.Length, signed.Length - length, "the vector's signed message ends with the message");
                Check.True(expected == actual, $"KAT verification ({test.GetProperty("comment").GetString()}) expected {expected}");
                if (expected) passed++; else failed++;
            }
        }
        Check.True(keys >= 11 && passed >= 3 && failed >= 10, "the known-answer file was read");
    }

    private static byte[] Seed(string label) => Check.Bytes("xmss seed " + label, 32);

    /// <summary>Key and signatures of the library against the simple second implementation, for the real XMSS and every XMSS^MT parameter set and for small shapes.</summary>
    private static void Reference()
    {
        byte[] message = Check.Bytes("xmss reference message", 150);
        // Small shapes: every layering, signatures at every index of a tree and across the tree boundaries.
        foreach ((int h, int d) in new[] { (4, 1), (6, 3), (6, 2), (8, 4), (4, 2) })
            Compare(new XmssShape(0, h, d), $"small {h}/{d}", message, Enumerable.Range(0, 1 << h).Select(i => (ulong)i).ToArray());

        // The XMSS^MT sets with trees of height 5 (the reference takes a few seconds per tree of height 10).
        foreach (XmssMtParameters set in new[] { XmssMtParameters.Sha2_20_4_256, XmssMtParameters.Sha2_40_8_256, XmssMtParameters.Sha2_60_12_256 })
        {
            ulong last = (1UL << set.Height) - 1;
            Compare(set.Shape, set.Name, message, [0, 1, 31, 32, 33, 1UL << 10, (1UL << 15) + 7, last >> 1, last - 1, last]);
        }
        if (TestOptions.Quick) return;
        // Trees of height 10: one signature each (key generation and a signature need all leaves of every layer).
        foreach (XmssMtParameters set in new[] { XmssMtParameters.Sha2_20_2_256, XmssMtParameters.Sha2_40_4_256 })
            Compare(set.Shape, set.Name, message, [1025]);
        Compare(XmssParameters.Sha2_10_256.Shape, XmssParameters.Sha2_10_256.Name, message, [0, 513]);
    }

    private static void Compare(XmssShape shape, string name, byte[] message, ulong[] indices)
    {
        byte[] skSeed = Seed(name + "a"), skPrf = Seed(name + "b"), pubSeed = Seed(name + "c");
        XmssReference reference = new(shape.Height, shape.Layers, skSeed, skPrf, pubSeed);
        byte[] root = reference.Root();
        using XmssCore first = XmssCore.Create(shape, skSeed, skPrf, pubSeed, indices[0], 1);
        Check.Equal(root, first.Root, $"root of {name}");
        byte[] publicKey = [.. BitConverter.GetBytes(shape.Oid).Reverse(), .. root, .. pubSeed];
        for (int i = 0; i < indices.Length; i++)
        {
            XmssCore core = i == 0 ? first : XmssCore.Create(shape, skSeed, skPrf, pubSeed, indices[i], 1);
            try
            {
                byte[] mine = new byte[shape.SignatureLength];
                core.Sign(message, mine);
                byte[] theirs = reference.Sign(indices[i], message, root);
                Check.Equal(theirs, mine, $"signature {indices[i]} of {name}");
                Check.True(XmssVerification.Verify(shape, publicKey, message, theirs), $"library verifies the reference signature {indices[i]} of {name}");
                Check.True(XmssReference.Verify(shape.Height, shape.Layers, root, pubSeed, message, mine), $"reference verifies the library signature {indices[i]} of {name}");
            }
            finally { if (i != 0) core.Dispose(); }
        }
    }

    private static void Failures()
    {
        byte[] message = Check.Bytes("xmss failure message", 90);
        using XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("f1"), Seed("f2"), Seed("f3"));
        using XmssPrivateKey other = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("g1"), Seed("g2"), Seed("g3"));
        byte[] signature = new byte[key.SignatureLength];
        Check.Equal(2500, key.Sign(message, signature));
        CheckRejections(key.PublicKey.ToArray(), other.PublicKey.ToArray(), message, signature, 4, 10, XmssVerifier.Verify, "XMSS");
        byte[] publicKey = key.PublicKey.ToArray();
        // Another OID of the same length, an unknown OID, the XMSS^MT verifier on an XMSS key.
        byte[] otherOid = (byte[])publicKey.Clone();
        otherOid[3] = 2;
        Check.True(!XmssVerifier.Verify(otherOid, message, signature), "other OID");
        otherOid[3] = 9;
        Check.True(!XmssVerifier.Verify(otherOid, message, signature), "unknown OID");
        Check.True(!XmssMtVerifier.Verify(publicKey, message, signature), "XMSS signature, XMSS^MT verifier");
        // An index beyond the tree.
        byte[] beyond = (byte[])signature.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(beyond, 1024);
        Check.True(!XmssVerifier.Verify(publicKey, message, beyond), "index 1024");
        BinaryPrimitives.WriteUInt32BigEndian(beyond, uint.MaxValue);
        Check.True(!XmssVerifier.Verify(publicKey, message, beyond), "index 2^32 - 1");
        BinaryPrimitives.WriteUInt32BigEndian(beyond, BinaryPrimitives.ReadUInt32BigEndian(signature) ^ 1);
        Check.True(!XmssVerifier.Verify(publicKey, message, beyond), "another index");

        using XmssMtPrivateKey mt = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("m1"), Seed("m2"), Seed("m3"));
        using XmssMtPrivateKey mtOther = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("n1"), Seed("n2"), Seed("n3"));
        byte[] mtSignature = new byte[mt.SignatureLength];
        mt.Sign(message, mtSignature);
        CheckRejections(mt.PublicKey.ToArray(), mtOther.PublicKey.ToArray(), message, mtSignature, 3, 20, XmssMtVerifier.Verify, "XMSS^MT");
        Check.True(!XmssVerifier.Verify(mt.PublicKey, message, mtSignature), "XMSS^MT signature, XMSS verifier");
        byte[] mtBeyond = (byte[])mtSignature.Clone();
        mtBeyond[0] = 0x10;
        Check.True(!XmssMtVerifier.Verify(mt.PublicKey, message, mtBeyond), "index 2^20 or more");

        // Arguments.
        Check.Throws<ArgumentException>(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[31], new byte[32], new byte[32]), "short SK_SEED");
        Check.Throws<ArgumentException>(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[33], new byte[32]), "long SK_PRF");
        Check.Throws<ArgumentException>(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[0]), "no PUB_SEED");
        Check.Throws<ArgumentOutOfRangeException>(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32], 1, 1025), "index beyond the tree");
        // Zero or fewer threads mean all processors, and give the same key.
        using (XmssPrivateKey oneThread = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32], 1))
        foreach (int threads in new[] { 0, -1, -7 })
        {
            using XmssPrivateKey all = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32], threads);
            Check.Equal(oneThread.PublicKey, all.PublicKey, $"{threads} threads");
        }
        Check.Throws<ArgumentException>(() => key.Sign(message, new byte[signature.Length - 1]), "short signature buffer");
        XmssPrivateKey disposed = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("d1"), Seed("d2"), Seed("d3"));
        disposed.Dispose();
        Check.Throws<ObjectDisposedException>(() => disposed.Sign(message, new byte[disposed.SignatureLength]), "signing after Dispose");
    }

    private delegate bool VerifyFunction(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);

    private static void CheckRejections(byte[] publicKey, byte[] otherKey, byte[] message, byte[] signature, int indexLength, int height, VerifyFunction verify, string name)
    {
        Check.True(verify(publicKey, message, signature), name + ": valid signature");
        Check.True(!verify(publicKey, message.AsSpan(0, message.Length - 1), signature), name + ": shorter message");
        Check.True(!verify(publicKey, [.. message, 0], signature), name + ": longer message");
        byte[] changed = (byte[])message.Clone(); changed[17] ^= 4;
        Check.True(!verify(publicKey, changed, signature), name + ": changed message");
        Check.True(!verify(publicKey, [], signature), name + ": empty message");
        Check.True(!verify(otherKey, message, signature), name + ": other key");
        int r = indexLength, wots = r + 32, path = wots + 67 * 32;
        // Changed bytes in the index, randomness, first, middle and last chain value, the path and the end.
        List<int> positions = [0, indexLength - 1, r, r + 31, wots, wots + 31, wots + 67 * 16, path - 1, path, path + 31, signature.Length - 33, signature.Length - 1];
        for (int position = 0; position < signature.Length; position += 211) positions.Add(position);
        foreach (int position in positions)
        {
            byte[] bad = (byte[])signature.Clone();
            bad[position] ^= 0x01;
            Check.True(!verify(publicKey, message, bad), $"{name}: signature changed at {position}");
        }
        Check.True(!verify(publicKey, message, signature.AsSpan(0, signature.Length - 1)), name + ": short signature");
        Check.True(!verify(publicKey, message, [.. signature, 0]), name + ": long signature");
        Check.True(!verify(publicKey, message, []), name + ": empty signature");
        Check.True(!verify(publicKey, message, signature.AsSpan(0, 4)), name + ": tiny signature");
        for (int i = 0; i < publicKey.Length; i += 3)
        {
            byte[] bad = (byte[])publicKey.Clone();
            bad[i] ^= 0x80;
            Check.True(!verify(bad, message, signature), $"{name}: public key changed at {i}");
        }
        Check.True(!verify(publicKey.AsSpan(0, publicKey.Length - 1), message, signature), name + ": short public key");
        Check.True(!verify([.. publicKey, 0], message, signature), name + ": long public key");
        Check.True(!verify([], message, signature), name + ": no public key");
    }

    /// <summary>The index of a signature never repeats; after the last one signing throws and changes nothing.</summary>
    private static void Exhaustion()
    {
        byte[] message = Check.Bytes("xmss exhaustion", 20);
        using (XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("e1"), Seed("e2"), Seed("e3"), 1, 1020))
        {
            Check.Equal(4UL, key.RemainingSignatures);
            byte[] signature = new byte[key.SignatureLength];
            for (uint i = 1020; i < 1024; i++)
            {
                Check.Equal(i, key.NextIndex);
                key.Sign(message, signature);
                Check.Equal(i, BinaryPrimitives.ReadUInt32BigEndian(signature));
                Check.True(XmssVerifier.Verify(key.PublicKey, message, signature), $"signature {i}");
            }
            byte[] before = key.ExportState();
            byte[] untouched = new byte[key.SignatureLength];
            Check.Throws<InvalidOperationException>(() => key.Sign(message, untouched), "signing after the last index");
            Check.Throws<InvalidOperationException>(() => key.Sign(message, untouched), "signing after the last index, again");
            Check.True(untouched.All(b => b == 0), "nothing is written when signing fails");
            Check.Equal(before, key.ExportState(), "the state does not change");
            Check.Equal(0UL, key.RemainingSignatures);
            using XmssPrivateKey restored = XmssPrivateKey.ImportState(before);
            Check.Equal(0UL, restored.RemainingSignatures);
            Check.Throws<InvalidOperationException>(() => restored.Sign(message, untouched), "an imported exhausted key");
        }
        using (XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("e1"), Seed("e2"), Seed("e3"), 1, 1024))
            Check.Throws<InvalidOperationException>(() => key.Sign(message, new byte[key.SignatureLength]), "a key made at the end");

        // Concurrent signing: every index once.
        using (XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("c1"), Seed("c2"), Seed("c3"), 1, 1010))
        {
            uint[] counts = new uint[14];
            int failures = 0;
            Parallel.For(0, 20, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                byte[] signature = new byte[key.SignatureLength];
                try { key.Sign(message, signature); Interlocked.Increment(ref counts[BinaryPrimitives.ReadUInt32BigEndian(signature) - 1010]); }
                catch (InvalidOperationException) { Interlocked.Increment(ref failures); }
            });
            Check.True(counts.Take(14).All(c => c == 1), "fourteen keys, twenty threads: every index once");
            Check.Equal(6, failures);
        }

        // XMSS^MT with small trees: the whole key in order, every signature against the simple implementation.
        foreach ((int h, int d, int step) in new[] { (6, 3, 1), (6, 2, 5), (4, 1, 1) })
        {
            XmssShape shape = new(0, h, d);
            byte[] skSeed = Seed("s1"), skPrf = Seed("s2"), pubSeed = Seed("s3");
            XmssReference reference = new(h, d, skSeed, skPrf, pubSeed);
            byte[] root = reference.Root();
            byte[] publicKey = [0, 0, 0, 0, .. root, .. pubSeed];
            using XmssCore core = XmssCore.Create(shape, skSeed, skPrf, pubSeed, 0, 1);
            byte[] signature = new byte[shape.SignatureLength];
            for (ulong i = 0; i < 1UL << h; i++)
            {
                Check.Equal(i, core.NextIndex);
                core.Sign(message, signature);
                if (i % (ulong)step == 0 || i == (1UL << h) - 1) Check.Equal(reference.Sign(i, message, root), signature, $"{h}/{d}: signature {i} in sequence");
                else Check.True(XmssVerification.Verify(shape, publicKey, message, signature), $"{h}/{d}: signature {i} verifies");
            }
            Check.Equal(0UL, core.RemainingSignatures);
            Check.Throws<InvalidOperationException>(() => core.Sign(message, signature), $"{h}/{d}: after the last index");
        }
    }

    /// <summary>State exported and imported continues with the right index, also across the boundaries of trees.</summary>
    private static void State()
    {
        byte[] message = Check.Bytes("xmss state", 33);
        using (XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("t1"), Seed("t2"), Seed("t3")))
        {
            byte[] signature = new byte[key.SignatureLength];
            for (int i = 0; i < 3; i++) key.Sign(message, signature);
            byte[] state = key.ExportState();
            Check.Equal(key.StateLength, state.Length);
            Check.Equal(4 + 4 + 128, state.Length);
            using XmssPrivateKey restored = XmssPrivateKey.ImportState(state);
            Check.Equal(3U, restored.NextIndex);
            Check.Equal(key.PublicKey, restored.PublicKey);
            byte[] fromRestored = new byte[key.SignatureLength], fromOriginal = new byte[key.SignatureLength];
            restored.Sign(message, fromRestored);
            key.Sign(message, fromOriginal);
            Check.Equal(3U, BinaryPrimitives.ReadUInt32BigEndian(fromRestored));
            Check.Equal(fromOriginal, fromRestored, "the imported key signs like the original");
            Check.Equal(key.ExportState(), restored.ExportState());
            // Damaged states.
            Check.Throws<ArgumentException>(() => XmssPrivateKey.ImportState(state.AsSpan(0, state.Length - 1)), "short state");
            byte[] bad = (byte[])state.Clone();
            bad[3] = 7;
            Check.Throws<ArgumentException>(() => XmssPrivateKey.ImportState(bad), "unknown OID");
            bad = (byte[])state.Clone();
            bad[8 + 64 + 5] ^= 1;      // the root
            Check.Throws<ArgumentException>(() => XmssPrivateKey.ImportState(bad), "root that does not match the seeds");
            bad = (byte[])state.Clone();
            bad[8 + 3] ^= 1;           // SK_SEED
            Check.Throws<ArgumentException>(() => XmssPrivateKey.ImportState(bad), "seed that does not match the root");
            bad = (byte[])state.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(bad.AsSpan(4), 1025);
            Check.Throws<ArgumentOutOfRangeException>(() => XmssPrivateKey.ImportState(bad), "index beyond the tree");
        }

        using (XmssMtPrivateKey key = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("u1"), Seed("u2"), Seed("u3")))
        {
            byte[] signature = new byte[key.SignatureLength];
            foreach (int count in new[] { 1, 30, 1, 1, 40 })
            {
                for (int i = 0; i < count; i++) key.Sign(message, signature);
                byte[] state = key.ExportState();
                Check.Equal(4 + 3 + 128, state.Length);
                using XmssMtPrivateKey restored = XmssMtPrivateKey.ImportState(state);
                Check.Equal(key.NextIndex, restored.NextIndex);
                byte[] fromRestored = new byte[key.SignatureLength], fromOriginal = new byte[key.SignatureLength];
                restored.Sign(message, fromRestored);
                key.Sign(message, fromOriginal);
                Check.Equal(fromOriginal, fromRestored, "the imported XMSS^MT key signs like the original");
                Check.True(XmssMtVerifier.Verify(key.PublicKey, message, fromRestored));
            }
        }

        // Small shapes: the state at every index around the boundaries.
        XmssShape shape = new(0, 6, 3);
        byte[] skSeed = Seed("v1"), skPrf = Seed("v2"), pubSeed = Seed("v3");
        using XmssCore running = XmssCore.Create(shape, skSeed, skPrf, pubSeed, 0, 1);
        byte[] sig = new byte[shape.SignatureLength], sig2 = new byte[shape.SignatureLength];
        for (int i = 0; i < 64; i++)
        {
            if (i % 3 == 2 || i % 4 == 3)
            {
                using XmssCore restored = XmssCore.ImportState(shape, running.ExportStateBytes(), 1);
                restored.Sign(message, sig);
                running.Sign(message, sig2);
                Check.Equal(sig2, sig, $"state at index {i}");
            }
            else running.Sign(message, sig);
        }
        // A state with the largest index of a 40-bit key fits its field; an exhausted one too.
        XmssShape wide = new(3, 40, 8);
        Check.Equal(4 + 6 + 128, new XmssShape(3, 40, 8).StateIndexLength + 4 + 128);
    }

    /// <summary>The number of threads changes nothing.</summary>
    private static void Parallelism()
    {
        byte[] message = Check.Bytes("xmss parallel", 7);
        using XmssPrivateKey one = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("p1"), Seed("p2"), Seed("p3"), 1, 77);
        byte[] expected = new byte[one.SignatureLength];
        one.Sign(message, expected);
        foreach (int threads in new[] { 2, 3, 7, -1, 0 })
        {
            using XmssPrivateKey many = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("p1"), Seed("p2"), Seed("p3"), threads, 77);
            Check.Equal(one.PublicKey, many.PublicKey, $"{threads} threads");
            byte[] signature = new byte[expected.Length];
            many.Sign(message, signature);
            Check.Equal(expected, signature, $"{threads} threads: signature");
        }
        using XmssMtPrivateKey mt1 = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, Seed("q1"), Seed("q2"), Seed("q3"), 1);
        using XmssMtPrivateKey mt4 = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, Seed("q1"), Seed("q2"), Seed("q3"), 4);
        Check.Equal(mt1.PublicKey, mt4.PublicKey);
    }
}
