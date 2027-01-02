// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nethermind.PQ.Xmss;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>
/// Tests of XMSS and XMSS^MT: published known-answer vectors for XMSS-SHA2_*_256 (key generation, signature
/// generation at a given index, verification), a second simple implementation written from the RFC for XMSS and every
/// XMSS^MT set, and the failures (changed inputs, exhaustion, state).
/// </summary>
[Parallelizable(ParallelScope.All)]
public class XmssTests
{
    private static byte[] Hex(JsonElement element, string name) => TestData.FromHex(element.GetProperty(name).GetString()!);

    [Test]
    public void Parameters()
    {
        (XmssParameters Set, uint Oid, int Height, int Signature)[] sets =
        [
            (XmssParameters.Sha2_10_256, 1, 10, 2500), (XmssParameters.Sha2_16_256, 2, 16, 2692), (XmssParameters.Sha2_20_256, 3, 20, 2820),
        ];
        foreach ((XmssParameters Set, uint Oid, int Height, int Signature) s in sets)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(s.Set.Oid, Is.EqualTo(s.Oid));
                Assert.That(s.Set.Height, Is.EqualTo(s.Height));
                Assert.That(s.Set.SignatureLength, Is.EqualTo(s.Signature));
                Assert.That(s.Set.PublicKeyLength, Is.EqualTo(68));
                Assert.That(XmssParameters.TryGet(s.Oid, out XmssParameters? found) && found == s.Set, Is.True);
            }
        }
        Assert.That(!XmssParameters.TryGet(0, out _) && !XmssParameters.TryGet(4, out _), Is.True);
        (XmssMtParameters Set, uint Oid, int H, int D, int Signature)[] mt =
        [
            (XmssMtParameters.Sha2_20_2_256, 1, 20, 2, 4963), (XmssMtParameters.Sha2_20_4_256, 2, 20, 4, 9251),
            (XmssMtParameters.Sha2_40_2_256, 3, 40, 2, 5605), (XmssMtParameters.Sha2_40_4_256, 4, 40, 4, 9893),
            (XmssMtParameters.Sha2_40_8_256, 5, 40, 8, 18469), (XmssMtParameters.Sha2_60_3_256, 6, 60, 3, 8392),
            (XmssMtParameters.Sha2_60_6_256, 7, 60, 6, 14824), (XmssMtParameters.Sha2_60_12_256, 8, 60, 12, 27688),
        ];
        foreach ((XmssMtParameters Set, uint Oid, int H, int D, int Signature) s in mt)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(s.Set.Oid, Is.EqualTo(s.Oid));
                Assert.That(s.Set.Height, Is.EqualTo(s.H));
                Assert.That(s.Set.Layers, Is.EqualTo(s.D));
                Assert.That(s.Set.SignatureLength, Is.EqualTo(s.Signature));   // RFC 8391 table: signature sizes
                Assert.That(XmssMtParameters.TryGet(s.Oid, out XmssMtParameters? found) && found == s.Set, Is.True);
            }
        }
        Assert.That(!XmssMtParameters.TryGet(0, out _) && !XmssMtParameters.TryGet(9, out _), Is.True);
    }

    private static XmssParameters ByOid(JsonElement group) => XmssParameters.TryGet(group.GetProperty("oid").GetUInt32(), out XmssParameters? p) ? p : throw new InvalidOperationException();

    /// <summary>The published vectors.</summary>
    private static IEnumerable<TestCaseData> Vectors(string kind) =>
        from JsonElement testGroup in JsonDocument.Parse(File.ReadAllBytes(TestData.DataFile("XmssKat.json"))).RootElement.GetProperty(kind).EnumerateArray()
        from (int Index, JsonElement Test) vector in testGroup.GetProperty("tests").EnumerateArray().Index()
        let name = $"{ByOid(testGroup)}, {vector.Index}"
        let data = new TestCaseData(testGroup, vector.Test).SetArgDisplayNames(name)
        // Height 16 takes seconds and height 20 up to a minute. One key of height 16 always runs.
        let isLong = kind == "keyGen" && (ByOid(testGroup).Height == 20 || (ByOid(testGroup).Height == 16 && vector.Index > 0))
        select isLong ? data.Explicit("Takes long").SetCategory("LongRunning") : data;

    /// <summary>The public key and the private key in the layout of the reference implementation, from the three seeds.</summary>
    [TestCaseSource(nameof(Vectors), new object[] { "keyGen" })]
    public void KeyGeneration(JsonElement group, JsonElement test)
    {
        using XmssPrivateKey key = XmssPrivateKey.FromSeedAndIndex(ByOid(group), Hex(test, "skSeed"), Hex(test, "skPrf"), Hex(test, "publicSeed"), 0, -1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(key.PublicKey.ToArray(), Is.EqualTo(Hex(test, "publicKey")), "public key");
            Assert.That(key.ExportState(), Is.EqualTo(Hex(test, "secretKey")), "private key");
        }
    }

    /// <summary>Signatures at given indices, byte for byte.</summary>
    [TestCaseSource(nameof(Vectors), new object[] { "sigGen" })]
    public void SignatureGeneration(JsonElement group, JsonElement test)
    {
        byte[] publicKey = Hex(group, "publicKey"), message = Hex(test, "message"), expected = Hex(test, "signature");
        using XmssPrivateKey key = XmssPrivateKey.FromSeedAndIndex(ByOid(group), Hex(group, "skSeed"), Hex(group, "skPrf"), Hex(group, "publicSeed"), test.GetProperty("q").GetUInt32(), -1);
        Assert.That(key.PublicKey.ToArray(), Is.EqualTo(publicKey), "public key");
        byte[] signature = new byte[key.SignatureLength];
        key.Sign(message, signature);
        using (Assert.EnterMultipleScope())
        {
            // The vectors give the signed message (signature followed by the message), as the reference implementation does.
            Assert.That(expected, Is.EqualTo((byte[])[.. signature, .. message]), "signature");
            Assert.That(XmssVerifier.Verify(publicKey, message, signature), Is.True);
        }
    }

    /// <summary>Good and damaged signatures.</summary>
    [TestCaseSource(nameof(Vectors), new object[] { "sigVer" })]
    public void Verification(JsonElement group, JsonElement test)
    {
        byte[] message = Hex(test, "message"), signed = Hex(test, "signature");
        int length = XmssParameters.TryGet(group.GetProperty("oid").GetUInt32(), out XmssParameters? p) ? p.SignatureLength : 0;
        // A signed message is the signature followed by the message; a damaged one may also change the length.
        bool actual = signed.Length >= length && XmssVerifier.Verify(Hex(group, "publicKey"), signed.AsSpan(length), signed.AsSpan(0, length));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signed.Length - length, Is.EqualTo(message.Length), "the vector's signed message ends with the message");
            Assert.That(actual, Is.EqualTo(test.GetProperty("testPassed").GetBoolean()), test.GetProperty("comment").GetString());
        }
    }

    private static byte[] Seed(string label) => TestData.Bytes("xmss seed " + label, 32);

    private static IEnumerable<TestCaseData> ReferenceCases()
    {
        // Small shapes: every layering, signatures at every index of a tree and across the tree boundaries.
        foreach ((int h, int d) in new[] { (4, 1), (6, 3), (6, 2), (8, 4), (4, 2) })
            yield return Case(new XmssShape(0, h, d), $"small {h}/{d}", Enumerable.Range(0, 1 << h).Select(i => (ulong)i).ToArray());

        // The XMSS^MT sets with trees of height 5 (the reference takes a few seconds per tree of height 10).
        foreach (XmssMtParameters set in new[] { XmssMtParameters.Sha2_20_4_256, XmssMtParameters.Sha2_40_8_256, XmssMtParameters.Sha2_60_12_256 })
        {
            ulong last = (1UL << set.Height) - 1;
            yield return Case(set.Shape, set.Name, [0, 1, 31, 32, 33, 1UL << 10, (1UL << 15) + 7, last >> 1, last - 1, last]);
        }

        // Trees of height 10: one signature each (key generation and a signature need all leaves of every layer).
        foreach (XmssMtParameters set in new[] { XmssMtParameters.Sha2_20_2_256, XmssMtParameters.Sha2_40_4_256 })
            yield return Case(set.Shape, set.Name, [1025]);
        yield return Case(XmssParameters.Sha2_10_256.Shape, XmssParameters.Sha2_10_256.Name, [0, 513]);

        static TestCaseData Case(XmssShape shape, string name, ulong[] indices) => new TestCaseData(shape, name, indices).SetArgDisplayNames(name);
    }

    /// <summary>Key and signatures of the library against the simple second implementation, for the real XMSS and every XMSS^MT parameter set and for small shapes.</summary>
    [TestCaseSource(nameof(ReferenceCases))]
    public void Reference(object shape, string name, ulong[] indices) => Compare((XmssShape)shape, name, TestData.Bytes("xmss reference message", 150), indices);

    private static void Compare(XmssShape shape, string name, byte[] message, ulong[] indices)
    {
        byte[] skSeed = Seed(name + "a"), skPrf = Seed(name + "b"), pubSeed = Seed(name + "c");
        XmssReference reference = new(shape.Height, shape.Layers, skSeed, skPrf, pubSeed);
        byte[] root = reference.Root();
        using XmssCore first = XmssCore.Create(shape, skSeed, skPrf, pubSeed, indices[0], 1);
        Assert.That(first.Root.ToArray(), Is.EqualTo(root), $"root of {name}");
        byte[] publicKey = [.. BitConverter.GetBytes(shape.Oid).Reverse(), .. root, .. pubSeed];
        for (int i = 0; i < indices.Length; i++)
        {
            XmssCore core = i == 0 ? first : XmssCore.Create(shape, skSeed, skPrf, pubSeed, indices[i], 1);
            try
            {
                byte[] mine = new byte[shape.SignatureLength];
                core.Sign(message, mine);
                byte[] theirs = reference.Sign(indices[i], message, root);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(mine, Is.EqualTo(theirs), $"signature {indices[i]} of {name}");
                    Assert.That(XmssVerification.Verify(shape, publicKey, message, theirs), Is.True, $"library verifies the reference signature {indices[i]} of {name}");
                    Assert.That(XmssReference.Verify(shape.Height, shape.Layers, root, pubSeed, message, mine), Is.True, $"reference verifies the library signature {indices[i]} of {name}");
                }
            }
            finally { if (i != 0) core.Dispose(); }
        }
    }

    [Test]
    public void Failures()
    {
        byte[] message = TestData.Bytes("xmss failure message", 90);
        using XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("f1"), Seed("f2"), Seed("f3"));
        using XmssPrivateKey other = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("g1"), Seed("g2"), Seed("g3"));
        byte[] signature = new byte[key.SignatureLength];
        Assert.That(key.Sign(message, signature), Is.EqualTo(2500));
        CheckRejections(key.PublicKey.ToArray(), other.PublicKey.ToArray(), message, signature, 4, 10, XmssVerifier.Verify, "XMSS");
        byte[] publicKey = key.PublicKey.ToArray();
        // Another OID of the same length, an unknown OID, the XMSS^MT verifier on an XMSS key.
        byte[] otherOid = (byte[])publicKey.Clone();
        otherOid[3] = 2;
        Assert.That(XmssVerifier.Verify(otherOid, message, signature), Is.False, "other OID");
        otherOid[3] = 9;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(XmssVerifier.Verify(otherOid, message, signature), Is.False, "unknown OID");
            Assert.That(XmssMtVerifier.Verify(publicKey, message, signature), Is.False, "XMSS signature, XMSS^MT verifier");
        }
        // An index beyond the tree.
        byte[] beyond = (byte[])signature.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(beyond, 1024);
        Assert.That(XmssVerifier.Verify(publicKey, message, beyond), Is.False, "index 1024");
        BinaryPrimitives.WriteUInt32BigEndian(beyond, uint.MaxValue);
        Assert.That(XmssVerifier.Verify(publicKey, message, beyond), Is.False, "index 2^32 - 1");
        BinaryPrimitives.WriteUInt32BigEndian(beyond, BinaryPrimitives.ReadUInt32BigEndian(signature) ^ 1);
        Assert.That(XmssVerifier.Verify(publicKey, message, beyond), Is.False, "another index");

        using XmssMtPrivateKey mt = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("m1"), Seed("m2"), Seed("m3"));
        using XmssMtPrivateKey mtOther = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("n1"), Seed("n2"), Seed("n3"));
        byte[] mtSignature = new byte[mt.SignatureLength];
        mt.Sign(message, mtSignature);
        CheckRejections(mt.PublicKey.ToArray(), mtOther.PublicKey.ToArray(), message, mtSignature, 3, 20, XmssMtVerifier.Verify, "XMSS^MT");
        Assert.That(XmssVerifier.Verify(mt.PublicKey, message, mtSignature), Is.False, "XMSS^MT signature, XMSS verifier");
        byte[] mtBeyond = (byte[])mtSignature.Clone();
        mtBeyond[0] = 0x10;
        Assert.That(XmssMtVerifier.Verify(mt.PublicKey, message, mtBeyond), Is.False, "index 2^20 or more");

        // Arguments.
        Assert.That(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[31], new byte[32], new byte[32]), Throws.InstanceOf<ArgumentException>(), "short SK_SEED");
        Assert.That(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[33], new byte[32]), Throws.InstanceOf<ArgumentException>(), "long SK_PRF");
        Assert.That(() => XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], []), Throws.InstanceOf<ArgumentException>(), "no PUB_SEED");
        Assert.That(() => XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32], 1025), Throws.InstanceOf<ArgumentOutOfRangeException>(), "index beyond the tree");
        // Zero or fewer threads mean all processors, and give the same key.
        using (XmssPrivateKey oneThread = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32]))
            foreach (int threads in new[] { 0, -1, -7 })
            {
                using XmssPrivateKey all = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, new byte[32], new byte[32], new byte[32], 0, threads);
                Assert.That(all.PublicKey.ToArray(), Is.EqualTo(oneThread.PublicKey.ToArray()), $"{threads} threads");
            }
        Assert.That(() => key.Sign(message, new byte[signature.Length - 1]), Throws.InstanceOf<ArgumentException>(), "short signature buffer");
        XmssPrivateKey disposed = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("d1"), Seed("d2"), Seed("d3"));
        disposed.Dispose();
        Assert.That(() => disposed.Sign(message, new byte[disposed.SignatureLength]), Throws.InstanceOf<ObjectDisposedException>(), "signing after Dispose");
    }

    private delegate bool VerifyFunction(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);

    private static void CheckRejections(byte[] publicKey, byte[] otherKey, byte[] message, byte[] signature, int indexLength, int height, VerifyFunction verify, string name)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(publicKey, message, signature), Is.True, name + ": valid signature");
            Assert.That(verify(publicKey, message.AsSpan(0, message.Length - 1), signature), Is.False, name + ": shorter message");
            Assert.That(verify(publicKey, [.. message, 0], signature), Is.False, name + ": longer message");
        }
        byte[] changed = (byte[])message.Clone(); changed[17] ^= 4;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(publicKey, changed, signature), Is.False, name + ": changed message");
            Assert.That(verify(publicKey, [], signature), Is.False, name + ": empty message");
            Assert.That(verify(otherKey, message, signature), Is.False, name + ": other key");
        }
        int r = indexLength, wots = r + 32, path = wots + 67 * 32;
        // Changed bytes in the index, randomness, first, middle and last chain value, the path and the end.
        List<int> positions = [0, indexLength - 1, r, r + 31, wots, wots + 31, wots + 67 * 16, path - 1, path, path + 31, signature.Length - 33, signature.Length - 1];
        for (int position = 0; position < signature.Length; position += 211) positions.Add(position);
        foreach (int position in positions)
        {
            byte[] bad = (byte[])signature.Clone();
            bad[position] ^= 0x01;
            Assert.That(verify(publicKey, message, bad), Is.False, $"{name}: signature changed at {position}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(publicKey, message, signature.AsSpan(0, signature.Length - 1)), Is.False, name + ": short signature");
            Assert.That(verify(publicKey, message, [.. signature, 0]), Is.False, name + ": long signature");
            Assert.That(verify(publicKey, message, []), Is.False, name + ": empty signature");
            Assert.That(verify(publicKey, message, signature.AsSpan(0, 4)), Is.False, name + ": tiny signature");
        }
        for (int i = 0; i < publicKey.Length; i += 3)
        {
            byte[] bad = (byte[])publicKey.Clone();
            bad[i] ^= 0x80;
            Assert.That(verify(bad, message, signature), Is.False, $"{name}: public key changed at {i}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(publicKey.AsSpan(0, publicKey.Length - 1), message, signature), Is.False, name + ": short public key");
            Assert.That(verify([.. publicKey, 0], message, signature), Is.False, name + ": long public key");
            Assert.That(verify([], message, signature), Is.False, name + ": no public key");
        }
    }

    /// <summary>The index of a signature never repeats; after the last one signing throws and changes nothing.</summary>
    [Test]
    public void Exhaustion()
    {
        byte[] message = TestData.Bytes("xmss exhaustion", 20);
        using (XmssPrivateKey key = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, Seed("e1"), Seed("e2"), Seed("e3"), 1020))
        {
            Assert.That(key.RemainingSignatures, Is.EqualTo(4UL));
            byte[] signature = new byte[key.SignatureLength];
            for (uint i = 1020; i < 1024; i++)
            {
                Assert.That(key.NextIndex, Is.EqualTo(i));
                key.Sign(message, signature);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(BinaryPrimitives.ReadUInt32BigEndian(signature), Is.EqualTo(i));
                    Assert.That(XmssVerifier.Verify(key.PublicKey, message, signature), Is.True, $"signature {i}");
                }
            }
            byte[] before = key.ExportState();
            byte[] untouched = new byte[key.SignatureLength];
            Assert.That(() => key.Sign(message, untouched), Throws.InstanceOf<InvalidOperationException>(), "signing after the last index");
            Assert.That(() => key.Sign(message, untouched), Throws.InstanceOf<InvalidOperationException>(), "signing after the last index, again");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(untouched.All(b => b == 0), Is.True, "nothing is written when signing fails");
                Assert.That(key.ExportState(), Is.EqualTo(before), "the state does not change");
                Assert.That(key.RemainingSignatures, Is.EqualTo(0UL));
            }
            using XmssPrivateKey restored = XmssPrivateKey.ImportState(before);
            Assert.That(restored.RemainingSignatures, Is.EqualTo(0UL));
            Assert.That(() => restored.Sign(message, untouched), Throws.InstanceOf<InvalidOperationException>(), "an imported exhausted key");
        }
        using (XmssPrivateKey key = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, Seed("e1"), Seed("e2"), Seed("e3"), 1024))
            Assert.That(() => key.Sign(message, new byte[key.SignatureLength]), Throws.InstanceOf<InvalidOperationException>(), "a key made at the end");

        // Concurrent signing: every index once.
        using (XmssPrivateKey key = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, Seed("c1"), Seed("c2"), Seed("c3"), 1010))
        {
            uint[] counts = new uint[14];
            int failures = 0;
            Parallel.For(0, 20, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                byte[] signature = new byte[key.SignatureLength];
                try { key.Sign(message, signature); Interlocked.Increment(ref counts[BinaryPrimitives.ReadUInt32BigEndian(signature) - 1010]); }
                catch (InvalidOperationException) { Interlocked.Increment(ref failures); }
            });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(counts.Take(14).All(c => c == 1), Is.True, "fourteen keys, twenty threads: every index once");
                Assert.That(failures, Is.EqualTo(6));
            }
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
                Assert.That(core.NextIndex, Is.EqualTo(i));
                core.Sign(message, signature);
                if (i % (ulong)step == 0 || i == (1UL << h) - 1) Assert.That(signature, Is.EqualTo(reference.Sign(i, message, root)), $"{h}/{d}: signature {i} in sequence");
                else Assert.That(XmssVerification.Verify(shape, publicKey, message, signature), Is.True, $"{h}/{d}: signature {i} verifies");
            }
            Assert.That(core.RemainingSignatures, Is.EqualTo(0UL));
            Assert.That(() => core.Sign(message, signature), Throws.InstanceOf<InvalidOperationException>(), $"{h}/{d}: after the last index");
        }
    }

    /// <summary>
    /// When a signature fails while the trees are renewed, its one-time key is lost, but the signatures after it are
    /// valid: no layer keeps the signature of a root that is gone.
    /// </summary>
    /// <param name="failing">The layer that fails to sign the new root below it.</param>
    /// <param name="next">The first index with new trees in all layers below that one.</param>
    [TestCase(1, 4UL)]
    [TestCase(1, 20UL)]
    [TestCase(2, 16UL)]
    [TestCase(2, 48UL)]
    public void FailedRenewal(int failing, ulong next)
    {
        byte[] message = TestData.Bytes("xmss failed renewal", 20);
        XmssShape shape = new(0, 6, 3);
        byte[] skSeed = Seed("f1"), skPrf = Seed("f2"), pubSeed = Seed("f3");
        XmssReference reference = new(shape.Height, shape.Layers, skSeed, skPrf, pubSeed);
        byte[] root = reference.Root();
        using XmssCore core = XmssCore.Create(shape, skSeed, skPrf, pubSeed, next - 1, 1);
        byte[] signature = new byte[shape.SignatureLength];
        core.Sign(message, signature);

        // The authentication path of a tree that is too high does not fit. The tree is a foreign one, so what it did write is wrong.
        XmssTree?[] trees = Trees(core);
        XmssTree? intact = trees[failing];
        using (XmssHasher hasher = new(skSeed, pubSeed)) trees[failing] = XmssTree.Build(hasher, (uint)failing, 77, shape.TreeHeight + 1, 1);
        Assert.That(() => core.Sign(message, signature), Throws.InstanceOf<ArgumentOutOfRangeException>());
        trees[failing] = intact;

        Assert.That(core.NextIndex, Is.EqualTo(next + 1), "the one-time key of the failed signature is used up");
        for (ulong i = next + 1; i < shape.SignatureCount; i++)
        {
            core.Sign(message, signature);
            Assert.That(signature, Is.EqualTo(reference.Sign(i, message, root)), $"signature {i}");
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_trees")]
    private static extern ref XmssTree?[] Trees(XmssCore core);

    /// <summary>State exported and imported continues with the right index, also across the boundaries of trees.</summary>
    [Test]
    public void State()
    {
        byte[] message = TestData.Bytes("xmss state", 33);
        using (XmssPrivateKey generated = XmssPrivateKey.Generate(XmssParameters.Sha2_10_256, maxDegreeOfParallelism: 0))
        using (XmssMtPrivateKey generatedMt = XmssMtPrivateKey.Generate(XmssMtParameters.Sha2_20_4_256))
        using (Assert.EnterMultipleScope())
        {
            Assert.That(generated.NextIndex, Is.Zero, "a generated XMSS key starts at the first index");
            Assert.That(generatedMt.NextIndex, Is.Zero, "a generated XMSS^MT key starts at the first index");
        }
        using (XmssPrivateKey key = XmssPrivateKey.FromSeed(XmssParameters.Sha2_10_256, Seed("t1"), Seed("t2"), Seed("t3")))
        {
            byte[] signature = new byte[key.SignatureLength];
            for (int i = 0; i < 3; i++) key.Sign(message, signature);
            byte[] state = key.ExportState();
            Assert.That(state.Length, Is.EqualTo(key.StateLength));
            Assert.That(state.Length, Is.EqualTo(4 + 4 + 128));
            using XmssPrivateKey restored = XmssPrivateKey.ImportState(state);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.NextIndex, Is.EqualTo(3U));
                Assert.That(restored.PublicKey.ToArray(), Is.EqualTo(key.PublicKey.ToArray()));
            }
            byte[] fromRestored = new byte[key.SignatureLength], fromOriginal = new byte[key.SignatureLength];
            restored.Sign(message, fromRestored);
            key.Sign(message, fromOriginal);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(BinaryPrimitives.ReadUInt32BigEndian(fromRestored), Is.EqualTo(3U));
                Assert.That(fromRestored, Is.EqualTo(fromOriginal), "the imported key signs like the original");
                Assert.That(restored.ExportState(), Is.EqualTo(key.ExportState()));
                // Damaged states.
                Assert.That(() => XmssPrivateKey.ImportState(state.AsSpan(0, state.Length - 1)), Throws.InstanceOf<ArgumentException>(), "short state");
            }
            byte[] bad = (byte[])state.Clone();
            bad[3] = 7;
            Assert.That(() => XmssPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentException>(), "unknown OID");
            bad = (byte[])state.Clone();
            bad[8 + 64 + 5] ^= 1;      // the root
            Assert.That(() => XmssPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentException>(), "root that does not match the seeds");
            bad = (byte[])state.Clone();
            bad[8 + 3] ^= 1;           // SK_SEED
            Assert.That(() => XmssPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentException>(), "seed that does not match the root");
            bad = (byte[])state.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(bad.AsSpan(4), 1025);
            Assert.That(() => XmssPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentOutOfRangeException>(), "index beyond the tree");
        }

        using (XmssMtPrivateKey key = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_4_256, Seed("u1"), Seed("u2"), Seed("u3")))
        {
            Assert.That(key.NextIndex, Is.Zero, "a key from its seeds starts at the first index");
            byte[] signature = new byte[key.SignatureLength];
            foreach (int count in new[] { 1, 30, 1, 1, 40 })
            {
                for (int i = 0; i < count; i++) key.Sign(message, signature);
                byte[] state = key.ExportState();
                Assert.That(state.Length, Is.EqualTo(4 + 3 + 128));
                using XmssMtPrivateKey restored = XmssMtPrivateKey.ImportState(state);
                using XmssMtPrivateKey rebuilt = XmssMtPrivateKey.FromSeedAndIndex(XmssMtParameters.Sha2_20_4_256, Seed("u1"), Seed("u2"), Seed("u3"), key.NextIndex);
                Assert.That(restored.NextIndex, Is.EqualTo(key.NextIndex));
                byte[] fromRestored = new byte[key.SignatureLength], fromRebuilt = new byte[key.SignatureLength], fromOriginal = new byte[key.SignatureLength];
                restored.Sign(message, fromRestored);
                rebuilt.Sign(message, fromRebuilt);
                key.Sign(message, fromOriginal);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(fromRestored, Is.EqualTo(fromOriginal), "the imported XMSS^MT key signs like the original");
                    Assert.That(fromRebuilt, Is.EqualTo(fromOriginal), "the XMSS^MT key of the seeds and the index signs like the original");
                    Assert.That(XmssMtVerifier.Verify(key.PublicKey, message, fromRestored), Is.True);
                }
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
                Assert.That(sig, Is.EqualTo(sig2), $"state at index {i}");
            }
            else running.Sign(message, sig);
        }
        // A state with the largest index of a 40-bit key fits its field; an exhausted one too.
        Assert.That(new XmssShape(3, 40, 8).StateIndexLength + 4 + 128, Is.EqualTo(4 + 6 + 128));
    }

    /// <summary>The number of threads changes nothing.</summary>
    [Test]
    public void Parallelism()
    {
        byte[] message = TestData.Bytes("xmss parallel", 7);
        using XmssPrivateKey one = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, Seed("p1"), Seed("p2"), Seed("p3"), 77);
        byte[] expected = new byte[one.SignatureLength];
        one.Sign(message, expected);
        foreach (int threads in new[] { 2, 3, 7, -1, 0 })
        {
            using XmssPrivateKey many = XmssPrivateKey.FromSeedAndIndex(XmssParameters.Sha2_10_256, Seed("p1"), Seed("p2"), Seed("p3"), 77, threads);
            Assert.That(many.PublicKey.ToArray(), Is.EqualTo(one.PublicKey.ToArray()), $"{threads} threads");
            byte[] signature = new byte[expected.Length];
            many.Sign(message, signature);
            Assert.That(signature, Is.EqualTo(expected), $"{threads} threads: signature");
        }
        using XmssMtPrivateKey mt1 = XmssMtPrivateKey.FromSeed(XmssMtParameters.Sha2_20_2_256, Seed("q1"), Seed("q2"), Seed("q3"));
        using XmssMtPrivateKey mt4 = XmssMtPrivateKey.FromSeedAndIndex(XmssMtParameters.Sha2_20_2_256, Seed("q1"), Seed("q2"), Seed("q3"), 0, 4);
        Assert.That(mt4.PublicKey.ToArray(), Is.EqualTo(mt1.PublicKey.ToArray()));
    }
}
