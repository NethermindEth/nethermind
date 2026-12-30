// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Nethermind.PQ.Lms;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>Tests of LMS and HSS: the vectors of RFC 8554 appendix F, NIST ACVP vectors, BouncyCastle in both directions, failures.</summary>
[Parallelizable(ParallelScope.All)]
public class LmsTests
{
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

    /// <summary>
    /// Checks every NIST ACVP key generated from a seed and I, plus samples of signing and verification
    /// including the expected failures.
    /// </summary>
    [Test]
    public void Acvp()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(TestData.DataFile("LmsAcvp.json")));
        JsonElement root = document.RootElement;
        int keys = 0, good = 0, bad = 0;
        foreach (JsonElement group in root.GetProperty("keyGen").EnumerateArray())
        {
            LmsParameters lms = Trees.Single(t => t.Name == group.GetProperty("lmsMode").GetString());
            LmotsParameters ots = OneTimes.Single(t => t.Name == group.GetProperty("lmOtsMode").GetString());
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                using LmsPrivateKey key = LmsPrivateKey.FromSeed(lms, ots, TestData.FromHex(test.GetProperty("seed").GetString()!), TestData.FromHex(test.GetProperty("i").GetString()!));
                Assert.That(key.PublicKey.ToArray(), Is.EqualTo(TestData.FromHex(test.GetProperty("publicKey").GetString()!)), $"ACVP key generation {lms.Name}/{ots.Name}");
                keys++;
            }
        }
        foreach (JsonElement group in root.GetProperty("sigGen").EnumerateArray())
        {
            byte[] publicKey = TestData.FromHex(group.GetProperty("publicKey").GetString()!);
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                byte[] message = TestData.FromHex(test.GetProperty("message").GetString()!), signature = TestData.FromHex(test.GetProperty("signature").GetString()!);
                Assert.That(LmsVerifier.Verify(publicKey, message, signature), Is.True, "ACVP generated signature verifies");
                signature[signature.Length / 2] ^= 0x10;
                Assert.That(LmsVerifier.Verify(publicKey, message, signature), Is.False, "ACVP generated signature, changed");
                good++;
            }
        }
        foreach (JsonElement group in root.GetProperty("sigVer").EnumerateArray())
        {
            byte[] publicKey = TestData.FromHex(group.GetProperty("publicKey").GetString()!);
            foreach (JsonElement test in group.GetProperty("tests").EnumerateArray())
            {
                bool expected = test.GetProperty("testPassed").GetBoolean();
                bool actual = LmsVerifier.Verify(publicKey, TestData.FromHex(test.GetProperty("message").GetString()!), TestData.FromHex(test.GetProperty("signature").GetString()!));
                Assert.That(expected, Is.EqualTo(actual), $"ACVP verification ({test.GetProperty("reason").GetString()}) expected {expected}");
                if (expected) good++; else bad++;
            }
        }
        Assert.That(keys >= 9 && good >= 16 && bad >= 8, Is.True, "the ACVP sample was read");
    }

    /// <summary>p and ls of the one-time parameter sets against the table of RFC 8554 section 4.1 and SP 800-208.</summary>
    [Test]
    public void Parameters()
    {
        (LmotsParameters Set, uint Type, int N, int W, int P, int Ls)[] expected =
        [
            (LmotsParameters.Sha256N32W1, 1, 32, 1, 265, 7), (LmotsParameters.Sha256N32W2, 2, 32, 2, 133, 6),
            (LmotsParameters.Sha256N32W4, 3, 32, 4, 67, 4), (LmotsParameters.Sha256N32W8, 4, 32, 8, 34, 0),
            (LmotsParameters.Sha256N24W1, 5, 24, 1, 200, 8), (LmotsParameters.Sha256N24W2, 6, 24, 2, 101, 6),
            (LmotsParameters.Sha256N24W4, 7, 24, 4, 51, 4), (LmotsParameters.Sha256N24W8, 8, 24, 8, 26, 0),
        ];
        foreach ((LmotsParameters Set, uint Type, int N, int W, int P, int Ls) e in expected)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(e.Set.TypeCode, Is.EqualTo(e.Type));
                Assert.That(e.Set.N, Is.EqualTo(e.N));
                Assert.That(e.Set.W, Is.EqualTo(e.W));
                Assert.That(e.Set.P, Is.EqualTo(e.P));
                Assert.That(e.Set.Ls, Is.EqualTo(e.Ls));
                Assert.That(LmotsParameters.TryGet(e.Type, out LmotsParameters? found) && found == e.Set, Is.True);
            }
        }
        Assert.That(!LmotsParameters.TryGet(0, out _) && !LmotsParameters.TryGet(9, out _), Is.True);
        LmsParameters[] trees =
        [
            LmsParameters.Sha256M32H5, LmsParameters.Sha256M32H10, LmsParameters.Sha256M32H15, LmsParameters.Sha256M32H20, LmsParameters.Sha256M32H25,
            LmsParameters.Sha256M24H5, LmsParameters.Sha256M24H10, LmsParameters.Sha256M24H15, LmsParameters.Sha256M24H20, LmsParameters.Sha256M24H25,
        ];
        for (int i = 0; i < trees.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trees[i].TypeCode, Is.EqualTo((uint)(5 + i)));
                Assert.That(trees[i].M, Is.EqualTo(i < 5 ? 32 : 24));
                Assert.That(trees[i].Height, Is.EqualTo(5 * (i % 5 + 1)));
                Assert.That(LmsParameters.TryGet(trees[i].TypeCode, out LmsParameters? found) && found == trees[i], Is.True);
            }
        }
        Assert.That(!LmsParameters.TryGet(4, out _) && !LmsParameters.TryGet(15, out _), Is.True);
    }

    [Test]
    public void RfcVectors()
    {
        // Test case 1 and 2 verify; the second also has the seeds, so keys and signatures are reproduced byte for byte.
        foreach ((string key, string message, string sig) in new[]
        {
            (LmsRfcVectors.Case1PublicKey, LmsRfcVectors.Case1Message, LmsRfcVectors.Case1Signature),
            (LmsRfcVectors.Case2PublicKey, LmsRfcVectors.Case2Message, LmsRfcVectors.Case2Signature),
        })
        {
            byte[] pk = TestData.FromHex(key), m = TestData.FromHex(message), s = TestData.FromHex(sig);
            Assert.That(HssVerifier.Verify(pk, m, s), Is.True, "RFC 8554 appendix F signature verifies");
        }

        byte[] seed = TestData.FromHex(LmsRfcVectors.Case2TopSeed), identifier = TestData.FromHex(LmsRfcVectors.Case2TopIdentifier);
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8)];
        byte[] expectedSignature = TestData.FromHex(LmsRfcVectors.Case2Signature);
        // The state of the key when the vector was made: leaf 3 of the top tree signed the second tree, whose leaf q signed the message.
        int bottomOffset = 4 + levels[0].SignatureLength + levels[1].Lms.PublicKeyLength;
        uint bottomQ = BinaryPrimitives.ReadUInt32BigEndian(expectedSignature.AsSpan(bottomOffset));
        byte[] state = new byte[2 + 8 * 2 + 4 * 2 + 16 + 32 + LmsState.DigestLength];
        state[0] = LmsState.Version; state[1] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(2), levels[0].Lms.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(6), levels[0].Ots.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(10), levels[1].Lms.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(14), levels[1].Ots.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(18), 4);
        BinaryPrimitives.WriteUInt32BigEndian(state.AsSpan(22), bottomQ);
        identifier.CopyTo(state.AsSpan(26));
        seed.CopyTo(state.AsSpan(42));
        LmsState.Seal(state, state.Length - LmsState.DigestLength);
        using HssPrivateKey hss = HssPrivateKey.ImportState(state);
        Assert.That(hss.PublicKey.ToArray(), Is.EqualTo(TestData.FromHex(LmsRfcVectors.Case2PublicKey)), "public key of RFC test case 2 from its seed");
        byte[] signature = new byte[hss.SignatureLength];
        Assert.That(hss.SignatureLength, Is.EqualTo(expectedSignature.Length));
        hss.Sign(TestData.FromHex(LmsRfcVectors.Case2Message), signature);
        Assert.That(signature, Is.EqualTo(expectedSignature), "signature of RFC test case 2 from its seed");
    }

    private static LmsPrivateKey Key(LmsParameters lms, LmotsParameters ots, string label, int dop = 1) =>
        LmsPrivateKey.FromSeedAndIndex(lms, ots, TestData.Bytes("seed " + label, ots.N), TestData.Bytes("identifier " + label, 16), 0, dop);

    /// <summary>A changed message, signature, public key or length is rejected; malformed input never throws.</summary>
    [Test]
    public void Failures()
    {
        byte[] message = TestData.Bytes("failure message", 100);
        foreach ((LmsParameters lms, LmotsParameters ots) in new[]
        {
            (LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), (LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W4),
            (LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8), (LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W2),
        })
        {
            using LmsPrivateKey key = Key(lms, ots, lms.Name + ots.Name);
            using LmsPrivateKey other = Key(lms, ots, "other " + lms.Name + ots.Name);
            byte[] signature = new byte[key.SignatureLength];
            Assert.That(key.Sign(message, signature), Is.EqualTo(signature.Length));
            byte[] publicKey = key.PublicKey.ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LmsVerifier.Verify(publicKey, message, signature), Is.True, "valid signature");
                Assert.That(LmsVerifier.Verify(publicKey, message.AsSpan(0, 99), signature), Is.False, "shorter message");
                Assert.That(LmsVerifier.Verify(publicKey, [.. message, 0], signature), Is.False, "longer message");
            }
            byte[] changed = (byte[])message.Clone(); changed[0] ^= 1;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LmsVerifier.Verify(publicKey, changed, signature), Is.False, "changed message");
                Assert.That(LmsVerifier.Verify(publicKey, [], signature), Is.False, "empty message");
                Assert.That(LmsVerifier.Verify(other.PublicKey, message, signature), Is.False, "other key");
            }
            // One changed byte at the start of each field and in the middle and at the end of the chain values and the path.
            int n = ots.N, otsStart = 4, cStart = 8, yStart = 8 + n, lmsTypeStart = 8 + n + ots.P * n, pathStart = lmsTypeStart + 4;
            foreach (int position in new[] { 0, 3, otsStart, otsStart + 3, cStart, cStart + n - 1, yStart, yStart + ots.P * n / 2, lmsTypeStart - 1, lmsTypeStart, lmsTypeStart + 3, pathStart, pathStart + n * lms.Height / 2, signature.Length - 1 })
            {
                byte[] bad = (byte[])signature.Clone();
                bad[position] ^= 0x01;
                Assert.That(LmsVerifier.Verify(publicKey, message, bad), Is.False, $"signature changed at {position}");
            }

            using (Assert.EnterMultipleScope())
            {
                // Wrong lengths.
                Assert.That(LmsVerifier.Verify(publicKey, message, signature.AsSpan(0, signature.Length - 1)), Is.False, "short signature");
                Assert.That(LmsVerifier.Verify(publicKey, message, [.. signature, 0]), Is.False, "long signature");
                Assert.That(LmsVerifier.Verify(publicKey, message, []), Is.False, "empty signature");
                Assert.That(LmsVerifier.Verify(publicKey, message, signature.AsSpan(0, 7)), Is.False, "tiny signature");
            }
            // The public key: every byte matters; wrong length.
            for (int i = 0; i < publicKey.Length; i += 3)
            {
                byte[] bad = (byte[])publicKey.Clone();
                bad[i] ^= 0x80;
                Assert.That(LmsVerifier.Verify(bad, message, signature), Is.False, $"public key changed at {i}");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(LmsVerifier.Verify(publicKey.AsSpan(0, publicKey.Length - 1), message, signature), Is.False, "short public key");
                Assert.That(LmsVerifier.Verify([.. publicKey, 0], message, signature), Is.False, "long public key");
                Assert.That(LmsVerifier.Verify([], message, signature), Is.False, "no public key");
            }
            // The leaf number beyond the tree.
            byte[] beyond = (byte[])signature.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(beyond, 1u << lms.Height);
            Assert.That(LmsVerifier.Verify(publicKey, message, beyond), Is.False, "leaf number beyond the tree");
            // A signature of another leaf number does not verify either.
            BinaryPrimitives.WriteUInt32BigEndian(beyond, BinaryPrimitives.ReadUInt32BigEndian(signature) ^ 1);
            Assert.That(LmsVerifier.Verify(publicKey, message, beyond), Is.False, "other leaf number");
        }

        // HSS: levels, Nspk, the signed public keys.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, TestData.Bytes("hss failure seed", 32), TestData.Bytes("hss failure id", 16));
        byte[] hssSignature = new byte[hss.SignatureLength];
        hss.Sign(message, hssSignature);
        byte[] hssKey = hss.PublicKey.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HssVerifier.Verify(hssKey, message, hssSignature), Is.True, "valid HSS signature");
            Assert.That(HssVerifier.Verify(hssKey, message.AsSpan(1), hssSignature), Is.False, "HSS: changed message");
        }
        for (int position = 0; position < hssSignature.Length; position += 97)
        {
            byte[] bad = (byte[])hssSignature.Clone();
            bad[position] ^= 0x04;
            Assert.That(HssVerifier.Verify(hssKey, message, bad), Is.False, $"HSS signature changed at {position}");
        }
        byte[] lastByte = (byte[])hssSignature.Clone();
        lastByte[^1] ^= 1;
        Assert.That(HssVerifier.Verify(hssKey, message, lastByte), Is.False, "HSS signature changed at the end");
        for (int position = 0; position < hssKey.Length; position += 5)
        {
            byte[] bad = (byte[])hssKey.Clone();
            bad[position] ^= 0x20;
            Assert.That(HssVerifier.Verify(bad, message, hssSignature), Is.False, $"HSS public key changed at {position}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HssVerifier.Verify(hssKey, message, hssSignature.AsSpan(0, hssSignature.Length - 1)), Is.False, "HSS: short signature");
            Assert.That(HssVerifier.Verify(hssKey, message, [.. hssSignature, 0]), Is.False, "HSS: long signature");
            Assert.That(!HssVerifier.Verify(hssKey, message, []) && !HssVerifier.Verify([], message, hssSignature), Is.True, "HSS: empty input");
        }
        byte[] twoLevels = (byte[])hssKey.Clone();
        twoLevels[3] = 2;
        Assert.That(HssVerifier.Verify(twoLevels, message, hssSignature), Is.False, "HSS: wrong number of levels in the key");
        byte[] zeroLevels = (byte[])hssKey.Clone();
        zeroLevels[3] = 0;
        Assert.That(HssVerifier.Verify(zeroLevels, message, hssSignature), Is.False, "HSS: no levels");
        byte[] nine = (byte[])hssKey.Clone();
        nine[3] = 9;
        Assert.That(HssVerifier.Verify(nine, message, hssSignature), Is.False, "HSS: nine levels");
        // An LMS public key and signature are not an HSS one.
        using LmsPrivateKey plain = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, "plain");
        byte[] plainSignature = new byte[plain.SignatureLength];
        plain.Sign(message, plainSignature);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HssVerifier.Verify(plain.PublicKey, message, plainSignature), Is.False, "an LMS signature is no HSS signature");
            Assert.That(LmsVerifier.Verify(hssKey, message, hssSignature), Is.False, "an HSS signature is no LMS signature");

            // Arguments of the key classes.
            Assert.That(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N24W4, new byte[24], new byte[16]), Throws.InstanceOf<ArgumentException>(), "tree and one-time sizes differ");
            Assert.That(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[31], new byte[16]), Throws.InstanceOf<ArgumentException>(), "short seed");
            Assert.That(() => LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[15]), Throws.InstanceOf<ArgumentException>(), "short identifier");
        }
        // Zero or fewer threads mean all processors, and give the same key.
        using (LmsPrivateKey oneThread = LmsPrivateKey.FromSeed(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[16]))
            foreach (int threads in new[] { 0, -1, -7 })
            {
                using LmsPrivateKey all = LmsPrivateKey.FromSeedAndIndex(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4, new byte[32], new byte[16], 0, threads);
                Assert.That(all.PublicKey.ToArray(), Is.EqualTo(oneThread.PublicKey.ToArray()), $"{threads} threads");
            }
        Assert.That(() => plain.Sign(message, new byte[plain.SignatureLength - 1]), Throws.InstanceOf<ArgumentException>(), "short signature buffer");
        Assert.That(() => HssPrivateKey.FromSeed([], new byte[32], new byte[16]), Throws.InstanceOf<ArgumentException>(), "no levels");
        Assert.That(() => HssPrivateKey.FromSeed(new LmsLevel[9].Select(_ => levels[0]).ToArray(), new byte[32], new byte[16]), Throws.InstanceOf<ArgumentException>(), "nine levels");
        // NIST SP 800-208, section 4: every level uses the hash function of the top tree.
        LmsLevel wide = new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8), narrow = new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => HssPrivateKey.FromSeed([wide, narrow], new byte[32], new byte[16]), Throws.InstanceOf<ArgumentException>(), "a shorter hash below the top tree");
            Assert.That(() => HssPrivateKey.FromSeed([narrow, wide], new byte[24], new byte[16]), Throws.InstanceOf<ArgumentException>(), "a longer hash below the top tree");
            Assert.That(() => HssPrivateKey.Generate([narrow, narrow, wide]), Throws.InstanceOf<ArgumentException>(), "a generated key with two hash sizes");
        }
        // The verifier still reads a signature with two hash sizes: here a tree signs the public key of a tree with
        // the shorter hash, which signs the message.
        using LmsPrivateKey top = Key(wide.Lms, wide.Ots, "two sizes, top"), bottom = Key(narrow.Lms, narrow.Ots, "two sizes, bottom");
        byte[] forBottom = new byte[top.SignatureLength], forMessage = new byte[bottom.SignatureLength];
        top.Sign(bottom.PublicKey, forBottom);
        bottom.Sign(message, forMessage);
        byte[] twoSizesKey = [0, 0, 0, 2, .. top.PublicKey], twoSizes = [0, 0, 0, 1, .. forBottom, .. bottom.PublicKey, .. forMessage];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HssVerifier.Verify(twoSizesKey, message, twoSizes), Is.True, "a signature with two hash sizes");
            Assert.That(HssVerifier.Verify(twoSizesKey, [.. message, 0], twoSizes), Is.False, "a signature with two hash sizes, another message");
        }
        Assert.That(() => hss.Sign(message, new byte[hss.SignatureLength - 1]), Throws.InstanceOf<ArgumentException>(), "HSS: short signature buffer");
        LmsPrivateKey disposed = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, "disposed");
        disposed.Dispose();
        Assert.That(() => disposed.Sign(message, new byte[disposed.SignatureLength]), Throws.InstanceOf<ObjectDisposedException>(), "signing after Dispose");
        Assert.That(() => LmsPrivateKey.ImportState(new byte[5]), Throws.InstanceOf<ArgumentException>(), "state too short");
        Assert.That(() => HssPrivateKey.ImportState(new byte[5]), Throws.InstanceOf<ArgumentException>(), "HSS state too short");
    }

    /// <summary>All one-time keys are used exactly once; signing after the last one throws and changes nothing.</summary>
    [Test]
    public void Exhaustion()
    {
        byte[] message = TestData.Bytes("exhaustion", 33);
        using (LmsPrivateKey key = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, "exhaustion"))
        {
            Assert.That(key.RemainingSignatures, Is.EqualTo(32UL));
            byte[] signature = new byte[key.SignatureLength];
            HashSet<uint> used = [];
            for (int i = 0; i < 32; i++)
            {
                Assert.That(key.NextIndex, Is.EqualTo((uint)i));
                key.Sign(message, signature);
                uint q = BinaryPrimitives.ReadUInt32BigEndian(signature);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(used.Add(q) && q == i, Is.True, "each index once, in order");
                    Assert.That(LmsVerifier.Verify(key.PublicKey, message, signature), Is.True);
                    Assert.That(key.RemainingSignatures, Is.EqualTo((ulong)(31 - i)));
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
            using (Assert.EnterMultipleScope())
            {
                Assert.That(indices.All(c => c == 1), Is.True, "forty concurrent signatures with 32 keys use every index once");
                Assert.That(failures, Is.EqualTo(8));
            }
        }

        // HSS with two levels of 32: 1024 signatures, the trees roll over, then the key is empty.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, TestData.Bytes("hss exhaustion seed", 32), TestData.Bytes("hss exhaustion id", 16));
        Assert.That(hss.RemainingSignatures, Is.EqualTo(1024UL));
        byte[] hssSignature = new byte[hss.SignatureLength];
        HashSet<string> seen = [];
        int pubOffset = 4 + levels[0].SignatureLength;
        for (int i = 0; i < 1024; i++)
        {
            hss.Sign(message, hssSignature);
            Assert.That(HssVerifier.Verify(hss.PublicKey, message, hssSignature), Is.True, $"HSS signature {i}");
            uint top = BinaryPrimitives.ReadUInt32BigEndian(hssSignature.AsSpan(4));
            uint bottom = BinaryPrimitives.ReadUInt32BigEndian(hssSignature.AsSpan(pubOffset + levels[1].Lms.PublicKeyLength));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(top == i / 32 && bottom == i % 32, Is.True, "the leaf of each tree in order");
                Assert.That(seen.Add($"{top}/{bottom}"), Is.True);
                Assert.That(hss.RemainingSignatures, Is.EqualTo((ulong)(1023 - i)));
            }
        }
        byte[] hssBefore = hss.ExportState();
        Assert.That(() => hss.Sign(message, hssSignature), Throws.InstanceOf<InvalidOperationException>(), "HSS: signing after the last index");
        Assert.That(hss.ExportState(), Is.EqualTo(hssBefore), "HSS: the state does not change");
    }

    /// <summary>Exported and re-imported state continues at the right index, with and without the tree.</summary>
    [Test]
    public void State()
    {
        byte[] message = TestData.Bytes("state", 10);
        using (LmsPrivateKey generated = LmsPrivateKey.Generate(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8))
            Assert.That(generated.NextIndex, Is.Zero, "a generated key starts at the first index");
        using (LmsPrivateKey key = Key(LmsParameters.Sha256M24H10, LmotsParameters.Sha256N24W4, "state"))
        {
            byte[] signature = new byte[key.SignatureLength];
            for (int i = 0; i < 5; i++) key.Sign(message, signature);
            foreach (bool withTree in new[] { false, true })
            {
                byte[] state = key.ExportState(withTree);
                Assert.That(state.Length, Is.EqualTo(key.StateLength(withTree)));
                using LmsPrivateKey restored = LmsPrivateKey.ImportState(state);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(restored.NextIndex, Is.EqualTo(5U));
                    Assert.That(restored.PublicKey.ToArray(), Is.EqualTo(key.PublicKey.ToArray()));
                    Assert.That(restored.RemainingSignatures, Is.EqualTo(key.RemainingSignatures));
                }
                byte[] again = new byte[key.SignatureLength];
                restored.Sign(message, again);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(BinaryPrimitives.ReadUInt32BigEndian(again), Is.EqualTo(5U));
                    Assert.That(LmsVerifier.Verify(key.PublicKey, message, again), Is.True);
                }
                // Signatures are deterministic: the original gives the same bytes at the same index.
                using LmsPrivateKey copy = LmsPrivateKey.ImportState(state);
                byte[] fromCopy = new byte[key.SignatureLength];
                copy.Sign(message, fromCopy);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(fromCopy, Is.EqualTo(again));
                    Assert.That(restored.NextIndex, Is.EqualTo(6U));
                    // Damaged states are refused.
                    Assert.That(() => LmsPrivateKey.ImportState(state.AsSpan(0, state.Length - 1)), Throws.InstanceOf<ArgumentException>(), "short state");
                }
                byte[] bad = (byte[])state.Clone();
                bad[0] = 9;
                Assert.That(() => LmsPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentException>(), "unknown version");
                bad = (byte[])state.Clone();
                BinaryPrimitives.WriteUInt32BigEndian(bad.AsSpan(10), (1u << 10) + 1);
                LmsState.Seal(bad, withTree ? LmsFields + 24 + LmsState.DigestLength : bad.Length - LmsState.DigestLength);
                Assert.That(() => LmsPrivateKey.ImportState(bad), Throws.InstanceOf<ArgumentException>(), "index beyond the tree");
            }
            byte[] next = new byte[key.SignatureLength];
            key.Sign(message, next);
            Assert.That(BinaryPrimitives.ReadUInt32BigEndian(next), Is.EqualTo(5U));
        }

        // A key at its last index continues for one signature, and an exhausted key stays exhausted after import.
        using (LmsPrivateKey key = LmsPrivateKey.FromSeedAndIndex(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1, TestData.Bytes("last", 32), TestData.Bytes("last id", 16), 31))
        {
            using LmsPrivateKey restored = LmsPrivateKey.ImportState(key.ExportState());
            byte[] signature = new byte[key.SignatureLength];
            restored.Sign(message, signature);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(BinaryPrimitives.ReadUInt32BigEndian(signature), Is.EqualTo(31U));
                Assert.That(LmsVerifier.Verify(key.PublicKey, message, signature), Is.True);
            }
            using LmsPrivateKey spent = LmsPrivateKey.ImportState(restored.ExportState());
            Assert.That(spent.RemainingSignatures, Is.EqualTo(0UL));
            Assert.That(() => spent.Sign(message, signature), Throws.InstanceOf<InvalidOperationException>(), "an imported exhausted key");
        }

        // HSS: state across a tree boundary.
        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W2), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, TestData.Bytes("hss state seed", 32), TestData.Bytes("hss state id", 16));
        byte[] hssSignature = new byte[hss.SignatureLength];
        foreach (int count in new[] { 1, 31, 1, 1, 70 })
        {
            for (int i = 0; i < count; i++) hss.Sign(message, hssSignature);
            byte[] state = hss.ExportState();
            Assert.That(state.Length, Is.EqualTo(hss.StateLength));
            using HssPrivateKey restored = HssPrivateKey.ImportState(state);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored.PublicKey.ToArray(), Is.EqualTo(hss.PublicKey.ToArray()));
                Assert.That(restored.RemainingSignatures, Is.EqualTo(hss.RemainingSignatures));
            }
            byte[] fromRestored = new byte[hss.SignatureLength], fromOriginal = new byte[hss.SignatureLength];
            restored.Sign(message, fromRestored);
            hss.Sign(message, fromOriginal);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fromRestored, Is.EqualTo(fromOriginal), "imported HSS state continues with the same signature");
                Assert.That(HssVerifier.Verify(hss.PublicKey, message, fromRestored), Is.True);
                Assert.That(restored.RemainingSignatures, Is.EqualTo(hss.RemainingSignatures));
            }
        }
        Assert.That(() => HssPrivateKey.ImportState(hss.ExportState().AsSpan(0, hss.StateLength - 1)), Throws.InstanceOf<ArgumentException>(), "HSS: short state");

        // A state has one hash size on all levels, as a new key has. Here the state of a key gets the parameter sets
        // with the other hash size for its lower level (bytes 10 to 17) and the checksum of that.
        LmsLevel wide = new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8), narrow = new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8);
        foreach ((LmsLevel top, LmsLevel below) in new[] { (wide, narrow), (narrow, wide) })
        {
            using HssPrivateKey uniform = HssPrivateKey.FromSeed([top, top], TestData.Bytes("two sizes seed", top.Ots.N), TestData.Bytes("two sizes id", 16));
            byte[] twoSizes = uniform.ExportState();
            BinaryPrimitives.WriteUInt32BigEndian(twoSizes.AsSpan(10), below.Lms.TypeCode);
            BinaryPrimitives.WriteUInt32BigEndian(twoSizes.AsSpan(14), below.Ots.TypeCode);
            LmsState.Seal(twoSizes, twoSizes.Length - LmsState.DigestLength);
            Assert.That(() => HssPrivateKey.ImportState(twoSizes), Throws.TypeOf<ArgumentException>().With.Message.Contains("hash size"), $"a state with {below.Lms.M} bytes of hash below {top.Lms.M}");
        }

        // The next index of each level (bytes 18 to 25 for two levels): a tree above the last has signed the tree
        // below it, and no index is beyond its tree of 32 leaves.
        using HssPrivateKey twoLevels = HssPrivateKey.FromSeed([wide, wide], TestData.Bytes("index seed", 32), TestData.Bytes("index id", 16));
        foreach ((int offset, uint index) in new[] { (18, 0u), (18, 33u), (18, uint.MaxValue), (22, 33u) })
        {
            byte[] badIndex = twoLevels.ExportState();
            BinaryPrimitives.WriteUInt32BigEndian(badIndex.AsSpan(offset), index);
            LmsState.Seal(badIndex, badIndex.Length - LmsState.DigestLength);
            Assert.That(() => HssPrivateKey.ImportState(badIndex), Throws.TypeOf<ArgumentException>(), $"a state with index {index} at byte {offset}");
        }
    }

    /// <summary>The length of an LMS state before the seed: version, tree flag, the two parameter sets, the next index and the identifier.</summary>
    private const int LmsFields = 2 + 12 + 16;

    /// <summary>
    /// A state with one changed bit is refused, wherever the bit is: in the seed or the tree it would give a key
    /// whose signatures do not verify, in the index one that signs with a used one-time key. So is a state of a
    /// wrong length with a good checksum, and a state in the format before the checksum. The checksum covers a tree
    /// through the digest that stands before it, which a key keeps from its import to its next export.
    /// </summary>
    [Test]
    public void StateChecksum()
    {
        byte[] message = TestData.Bytes("checksum", 10);
        using LmsPrivateKey lms = Key(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W8, "checksum");
        LmsLevel[] levels = [new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W8), new(LmsParameters.Sha256M24H5, LmotsParameters.Sha256N24W4)];
        using HssPrivateKey hss = HssPrivateKey.FromSeed(levels, TestData.Bytes("checksum seed", 24), TestData.Bytes("checksum id", 16));
        byte[] signature = new byte[lms.SignatureLength], hssSignature = new byte[hss.SignatureLength];
        for (int i = 0; i < 3; i++)
        {
            lms.Sign(message, signature);
            hss.Sign(message, hssSignature);
        }

        (byte[] PublicKey, ulong Remaining, byte[] Signature) Lms(byte[] state)
        {
            using LmsPrivateKey key = LmsPrivateKey.ImportState(state);
            byte[] next = new byte[key.SignatureLength];
            key.Sign(message, next);
            return (key.PublicKey.ToArray(), key.RemainingSignatures, next);
        }
        (byte[] PublicKey, ulong Remaining, byte[] Signature) Hss(byte[] state)
        {
            using HssPrivateKey key = HssPrivateKey.ImportState(state);
            byte[] next = new byte[key.SignatureLength];
            key.Sign(message, next);
            return (key.PublicKey.ToArray(), key.RemainingSignatures, next);
        }

        byte[] LmsAgain(byte[] state, bool withTree)
        {
            using LmsPrivateKey key = LmsPrivateKey.ImportState(state);
            return key.ExportState(withTree);
        }
        byte[] HssAgain(byte[] state)
        {
            using HssPrivateKey key = HssPrivateKey.ImportState(state);
            return key.ExportState();
        }

        // Covered: the number of bytes that the checksum is the SHA-256 of. With a tree they end with its digest.
        int beforeTree = LmsFields + 32 + LmsState.DigestLength;
        (string Name, Func<byte[], int> Export, Func<byte[], (byte[] PublicKey, ulong Remaining, byte[] Signature)> Use, Func<byte[], byte[]> Again, Func<byte[], int> Covered)[] cases =
        [
            ("LMS", buffer => lms.ExportState(buffer), Lms, state => LmsAgain(state, false), state => state.Length - LmsState.DigestLength),
            ("LMS with the tree", buffer => lms.ExportState(buffer, true), Lms, state => LmsAgain(state, true), _ => beforeTree),
            ("HSS", buffer => hss.ExportState(buffer), Hss, HssAgain, state => state.Length - LmsState.DigestLength),
        ];
        foreach ((string name, Func<byte[], int> export, Func<byte[], (byte[] PublicKey, ulong Remaining, byte[] Signature)> use, Func<byte[], byte[]> again, Func<byte[], int> covered) in cases)
        {
            // The state is the start of a longer buffer; the rest stays as it was.
            byte[] wide = new byte[4096];
            wide.AsSpan().Fill(0xA5);
            byte[] state = wide[..export(wide)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(wide.AsSpan(state.Length).ToArray(), Is.All.EqualTo(0xA5), $"{name}: the buffer after the state");
                Assert.That(state[^LmsState.DigestLength..], Is.EqualTo(SHA256.HashData(state.AsSpan(0, covered(state)))), $"{name}: the checksum");
                Assert.That(again(state), Is.EqualTo(state), $"{name}: the state of the imported key");
            }
            use(state);

            // Not InstanceOf: a damaged state that got past the checks would end in an ArgumentOutOfRangeException.
            for (int bit = 0; bit < 8 * state.Length; bit++)
            {
                state[bit >> 3] ^= (byte)(1 << (bit & 7));
                Assert.That(() => use(state), Throws.TypeOf<ArgumentException>(), $"{name}: bit {bit}");
                state[bit >> 3] ^= (byte)(1 << (bit & 7));
            }

            byte[] body = state[..^LmsState.DigestLength];
            foreach (byte[] wrongLength in new byte[][] { body[..^1], [.. body, 0] })
            {
                byte[] resealed = [.. wrongLength, .. new byte[LmsState.DigestLength]];
                LmsState.Seal(resealed, covered(resealed));
                Assert.That(() => use(resealed), Throws.TypeOf<ArgumentException>(), $"{name}: {wrongLength.Length} bytes and their checksum");
            }
            foreach (byte[] start in new byte[][] { [1], [2], [2, 1, 0], state[..31], state[..32], state[..33] })
                Assert.That(() => use(start), Throws.TypeOf<ArgumentException>(), $"{name}: only the first {start.Length} bytes, format {start[0]}");
            foreach (int kept in new[] { 2, 14, 25 })
            {
                byte[] cut = [.. state[..kept], .. new byte[LmsState.DigestLength]];
                LmsState.Seal(cut, kept);
                Assert.That(() => use(cut), Throws.TypeOf<ArgumentException>(), $"{name}: the first {kept} bytes and their checksum");
            }

            body[0] = 1;
            Assert.That(() => use(body), Throws.TypeOf<ArgumentException>(), $"{name}: the format before the checksum");
            byte[] otherVersion = (byte[])state.Clone();
            otherVersion[0] = 3;
            LmsState.Seal(otherVersion, covered(otherVersion));
            Assert.That(() => use(otherVersion), Throws.TypeOf<ArgumentException>(), $"{name}: another version with its checksum");
        }

        byte[] withTree = lms.ExportState(true);
        Assert.That(withTree[(beforeTree - LmsState.DigestLength)..beforeTree], Is.EqualTo(SHA256.HashData(withTree.AsSpan(beforeTree..^LmsState.DigestLength))), "the digest of the tree stands before the tree");
    }

    /// <summary>The number of threads changes nothing; the partly stored tree of height 25 gives the same paths.</summary>
    [Test]
    public void Parallelism()
    {
        byte[] message = TestData.Bytes("parallel", 5);
        foreach ((LmsParameters lms, LmotsParameters ots) in new[] { (LmsParameters.Sha256M32H10, LmotsParameters.Sha256N32W2), (LmsParameters.Sha256M24H15, LmotsParameters.Sha256N24W1) })
        {
            using LmsPrivateKey one = Key(lms, ots, "parallel " + lms.Name);
            foreach (int threads in new[] { 2, 3, -1, 0 })
            {
                using LmsPrivateKey many = Key(lms, ots, "parallel " + lms.Name, threads);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(many.PublicKey.ToArray(), Is.EqualTo(one.PublicKey.ToArray()), $"{threads} threads");
                    Assert.That(many.ExportState(true), Is.EqualTo(one.ExportState(true)), $"same tree with {threads} threads");
                }
            }
        }

        // Trees that keep only the upper levels (what height 25 does) give the same root and paths as the whole tree.
        LmsParameters tall = LmsParameters.Sha256M32H10;
        LmotsParameters ots2 = LmotsParameters.Sha256N32W1;
        LmsKeyMaterial material = new(tall, ots2, TestData.Bytes("cache id", 16), TestData.Bytes("cache seed", 32));
        LmsTree whole = LmsTree.Build(material, 1, 0);
        foreach (int cacheHeight in new[] { 1, 4, 5, 9 })
        {
            LmsTree part = LmsTree.Build(material, 2, cacheHeight);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(part.Root.ToArray(), Is.EqualTo(whole.Root.ToArray()), $"root with cache height {cacheHeight}");
                Assert.That(part.StoredBytes < whole.StoredBytes, Is.True);
            }
            byte[] a = new byte[10 * 32], b = new byte[10 * 32];
            foreach (uint q in new uint[] { 0, 1, 5, 31, 32, 517, 1023 })
            {
                whole.AuthPath(material, q, a);
                part.AuthPath(material, q, b);
                Assert.That(b, Is.EqualTo(a), $"path of leaf {q} with cache height {cacheHeight}");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            // A subtree of height 25 stores 64 MiB and the lowest five levels are recomputed.
            Assert.That(LmsTree.DefaultCacheHeight(25), Is.EqualTo(5));
            Assert.That(LmsTree.DefaultCacheHeight(20), Is.EqualTo(0));
        }

        LmsLevel[] levels = [new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1), new(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W1)];
        using HssPrivateKey h1 = HssPrivateKey.FromSeed(levels, TestData.Bytes("hss par", 32), TestData.Bytes("hss par id", 16), 1);
        using HssPrivateKey h4 = HssPrivateKey.FromSeed(levels, TestData.Bytes("hss par", 32), TestData.Bytes("hss par id", 16), 4);
        Assert.That(h4.PublicKey.ToArray(), Is.EqualTo(h1.PublicKey.ToArray()));
        byte[] s1 = new byte[h1.SignatureLength], s4 = new byte[h1.SignatureLength];
        for (int i = 0; i < 40; i++) { h1.Sign(message, s1); h4.Sign(message, s4); Assert.That(s4, Is.EqualTo(s1)); }
    }
}
