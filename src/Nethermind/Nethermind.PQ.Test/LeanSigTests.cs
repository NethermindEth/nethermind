// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;
using Nethermind.PQ.Ethereum.LeanSig;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>Tests of leanSig: field, Poseidon1, the tweakable hash, and the signature scheme.</summary>
[Parallelizable(ParallelScope.All)]
public class LeanSigTests
{
    private static readonly LeanSigParameters Test = LeanSigParameters.Test, Prod = LeanSigParameters.Prod;

    [Test]
    public void Field()
    {
        Random random = new(11);
        const ulong p = LeanSigReference.P;
        uint[] special = [0, 1, 2, (uint)p - 1, (uint)p - 2, (uint)(p / 2), 0x00FFFFFF, 0x01000000];
        for (int n = 0; n < 20000; n++)
        {
            uint a = n < 64 ? special[n % 8] : (uint)random.NextInt64(0, (long)p);
            uint b = n < 64 ? special[n / 8] : (uint)random.NextInt64(0, (long)p);
            uint am = LeanSigField.ToMonty(a), bm = LeanSigField.ToMonty(b);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeanSigField.FromMonty(am), Is.EqualTo(a), "Montgomery round trip");
                Assert.That(LeanSigField.FromMonty(LeanSigField.Mul(am, bm)), Is.EqualTo(a * (ulong)b % p), "mul");
                Assert.That(LeanSigField.FromMonty(LeanSigField.Add(am, bm)), Is.EqualTo((a + (ulong)b) % p), "add");
                Assert.That(LeanSigField.FromMonty(LeanSigField.Sub(am, bm)), Is.EqualTo((a + p - b) % p), "sub");
                Assert.That(PoseidonTables.FromInternal(PoseidonTables.ToInternal(a)), Is.EqualTo(a), "internal form round trip");
            }
        }
    }

    // Plonky3 koala-bear/src/poseidon1.rs, as quoted in leanSpec tests/spec/crypto/test_poseidon.py.
    private static readonly uint[] Expected16 =
    [
        610090613, 935319874, 1893335292, 796792199, 356405232, 552237741, 55134556, 1215104204,
        1823723405, 1133298033, 1780633798, 1453946561, 710069176, 1128629550, 1917333254, 1175481618,
    ];

    private static readonly uint[] Expected24 =
    [
        511672087, 215882318, 237782537, 740528428, 712760904, 54615367, 751514671, 110231969,
        1905276435, 992525666, 918312360, 18628693, 749929200, 1916418953, 691276896, 1112901727,
        1163558623, 882867603, 673396520, 1480278156, 1402044758, 1693467175, 1766273044, 433841551,
    ];

    [Test]
    public void Permutation()
    {
        foreach (int width in new[] { 16, 24 })
        {
            uint[] expected = width == 16 ? Expected16 : Expected24;
            ulong[] input = Enumerable.Range(0, width).Select(i => (ulong)i).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LeanSigReference.Permute(input).SequenceEqual(expected.Select(x => (ulong)x)), Is.True, $"reference permutation {width}");
                Assert.That(LeanSigReference.PermuteBig(input).SequenceEqual(expected.Select(x => (ulong)x)), Is.True, $"BigInteger permutation {width}");
            }
            uint[] state = Enumerable.Range(0, width).Select(i => (uint)i).ToArray();
            LeanSigPoseidon.PermuteCanonical(state);
            Assert.That(state.SequenceEqual(expected), Is.True, $"permutation {width}");

            // Random states and the edge values of the consensus vectors (all zero, all one, p - 1 and small values).
            Random random = new(width);
            for (int n = 0; n < 200; n++)
            {
                ulong[] x = n switch
                {
                    0 => new ulong[width],
                    1 => Enumerable.Repeat(1UL, width).ToArray(),
                    2 => Enumerable.Range(0, width).Select(i => i % 2 == 0 ? LeanSigReference.P - 1 : (ulong)i).ToArray(),
                    3 => Enumerable.Repeat(LeanSigReference.P - 1, width).ToArray(),
                    _ => Enumerable.Range(0, width).Select(_ => (ulong)random.NextInt64(0, (long)LeanSigReference.P)).ToArray(),
                };
                ulong[] naive = LeanSigReference.Permute(x);
                if (n < 8) Assert.That(LeanSigReference.PermuteBig(x).SequenceEqual(naive), Is.True, "BigInteger against ulong");
                uint[] fast = x.Select(v => (uint)v).ToArray();
                LeanSigPoseidon.PermuteCanonical(fast);
                Assert.That(fast.Select(v => (ulong)v).SequenceEqual(naive), Is.True, $"permutation {width} against reference");
                // The entry point the scheme uses (for width 24 the in-state vector path where AVX-512 exists).
                uint[] used = x.Select(v => PoseidonTables.ToInternal((uint)v)).ToArray();
                if (width == 16) LeanSigPoseidon.Permute16(used); else LeanSigPoseidon.Permute24(used);
                Assert.That(used.Select(v => (ulong)PoseidonTables.FromInternal(v)).SequenceEqual(naive), Is.True, $"permutation {width} entry point against reference");
            }
        }
    }

    [Test]
    public void BatchedPermutation()
    {
        Random random = new(3);
        foreach (int width in new[] { 16, 24 })
        {
            for (int n = 0; n < 50; n++)
            {
                uint[] states = new uint[width * 16];
                for (int j = 0; j < states.Length; j++) states[j] = PoseidonTables.ToInternal((uint)random.NextInt64(0, (long)LeanSigReference.P));
                if (n == 0) Array.Fill(states, PoseidonTables.ToInternal((uint)LeanSigReference.P - 1));
                uint[] expected = new uint[states.Length];
                uint[] one = new uint[width];
                for (int k = 0; k < 16; k++)
                {
                    for (int i = 0; i < width; i++) one[i] = states[16 * i + k];
                    if (width == 16) LeanSigPoseidon.Permute16(one); else LeanSigPoseidon.Permute24(one);
                    for (int i = 0; i < width; i++) expected[16 * i + k] = one[i];
                }
                for (int level = 0; level <= LeanSigPoseidon.Level; level++)
                {
                    uint[] copy = (uint[])states.Clone();
                    LeanSigPoseidon.PermuteX16(copy, width == 16 ? PoseidonTables.Width16 : PoseidonTables.Width24, level);
                    Assert.That(copy.SequenceEqual(expected), Is.True, $"sixteen width-{width} permutations at level {level}");
                }
            }
        }
    }

    private static uint[] Canonical(IEnumerable<ulong> values) => values.Select(v => (uint)v).ToArray();

    [Test]
    public void SpecVectors()
    {
        // Frozen values of leanSpec tests/spec/crypto/xmss/test_poseidon.py, against the reference.
        List<ulong> zeroToSeven = Enumerable.Range(0, 8).Select(i => (ulong)i).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSigReference.Compress(zeroToSeven, 16, 8).SequenceEqual(new ulong[] { 1322417907UL, 1303287496, 1541273089, 1618220094, 1711479283, 239494928, 1755981565, 1393953151 }), Is.True, "compress 16");
            Assert.That(LeanSigReference.Compress(zeroToSeven, 24, 8).SequenceEqual(new ulong[] { 1114630880UL, 1895839298, 1019726674, 919764788, 323823531, 372774729, 1191983079, 70660318 }), Is.True, "compress 24");
        }
        ulong[] separator = [627826400, 1244476188, 370678638, 978729783, 1996000804, 1380088873, 1753334201, 433326939, 1294775677];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSigReference.SafeDomainSeparator([5, 2, 4, 8], 9).SequenceEqual(separator), Is.True, "reference domain separator");
            Assert.That(LeanSigHasher.DomainSeparator([5, 2, 4, 8], 9).Select(PoseidonTables.FromInternal).SequenceEqual(Canonical(separator)), Is.True, "domain separator");
        }
        List<ulong> capacity = LeanSigReference.SafeDomainSeparator([1, 2, 3, 4], 9);
        Assert.That(LeanSigReference.Sponge([1, 1, 1, 1, 1], capacity, 8, 24).SequenceEqual(new ulong[] { 477552014UL, 972552740, 1695413639, 12018845, 1258639896, 1015276872, 1156253900, 190862312 }), Is.True, "sponge");

        // The chain tweak vector: parameter all one, digest 0..7, epoch 0, chain 1, step 1.
        ulong[] chainExpected = [486628877, 1489818024, 465621198, 1039062572, 735121219, 2072497154, 800300299, 543601961];
        List<ulong> ones = [1, 1, 1, 1, 1];
        Assert.That(LeanSigReference.TweakHash(LeanSigReferenceConfig.Test, ones, LeanSigReference.ChainTweak(0, 1, 1), [zeroToSeven]).SequenceEqual(chainExpected), Is.True, "reference chain tweak hash");
        LeanSigHasher hasher = new(Test, [1, 1, 1, 1, 1]);
        uint[] digest = Enumerable.Range(0, 8).Select(i => PoseidonTables.ToInternal((uint)i)).ToArray();
        hasher.Chain(0, 1, 0, 1, digest);
        Assert.That(digest.Select(PoseidonTables.FromInternal).SequenceEqual(Canonical(chainExpected)), Is.True, "chain tweak hash");

        // test_encoding.py: rho = int_to_base_p(3) on the all-zero message at epoch 0 gives [3, 0, 3, 0]; rho = 0 is rejected.
        uint[] prefix = new uint[16];
        hasher.MessageHashPrefix(new byte[32], 0, prefix);
        byte[] digits = new byte[4];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasher.Codeword(prefix, [3, 0, 0, 0, 0, 0, 0], digits) && digits.SequenceEqual(new byte[] { 3, 0, 3, 0 }), Is.True, "target-sum encoding vector");
            Assert.That(hasher.Codeword(prefix, [0, 0, 0, 0, 0, 0, 0], digits), Is.False, "target-sum rejection vector");
            Assert.That(LeanSigReference.TargetSumEncode(LeanSigReferenceConfig.Test, ones, 0, [3, 0, 0, 0, 0, 0, 0], new byte[32])!.SequenceEqual(new[] { 3, 0, 3, 0 }), Is.True, "reference encoding vector");
        }

        // Message encoding against BigInteger on random messages; int_to_base_p vectors of test_field.py.
        Random random = new(5);
        for (int n = 0; n < 50; n++)
        {
            byte[] message = new byte[32];
            random.NextBytes(message);
            if (n == 0) Array.Fill(message, (byte)0xFF);
            uint[] limbs = new uint[9];
            LeanSigHasher.EncodeMessage(message, limbs);
            Assert.That(limbs.SequenceEqual(Canonical(LeanSigReference.EncodeMessage(LeanSigReferenceConfig.Test, message))), Is.True, "message encoding");
        }
        System.Numerics.BigInteger p = LeanSigReference.P;
        Assert.That(LeanSigReference.IntToBaseP(3 * p * p + 2 * p + 1, 4).SequenceEqual(new ulong[] { 1, 2, 3, 0 }), Is.True, "int_to_base_p");

        // The PRF against BouncyCastle's SHAKE128 in the reference.
        byte[] key = TestData.Bytes("leansig prf key", 32);
        uint[] epochs = [10, 11, 0, 1, 255, 65536, 0xFFFFFFFF, 7];
        int[] chains = [20, 20, 0, 45, 3, 1, 2, 0];
        uint[] starts = new uint[64];
        LeanSigPrf.ChainStartsX8(key, epochs, chains, starts);
        for (int k = 0; k < 8; k++)
            Assert.That(starts.AsSpan(8 * k, 8).SequenceEqual(Canonical(LeanSigReference.DeriveChainStart(LeanSigReferenceConfig.Prod, key, epochs[k], (ulong)chains[k]))), Is.True, "chain start");
        byte[] msg = TestData.Bytes("leansig message", 32);
        uint[] rhos = new uint[56];
        LeanSigPrf.RandomnessX8(key, 12345, msg, 40, 7, rhos);
        for (int k = 0; k < 8; k++)
            Assert.That(rhos.AsSpan(7 * k, 7).SequenceEqual(Canonical(LeanSigReference.DeriveRandomness(LeanSigReferenceConfig.Prod, key, 12345, msg, 40 + (ulong)k))), Is.True, "randomness");
    }

    [Test]
    public void Sizes()
    {
        using (Assert.EnterMultipleScope())
        {
            // leanSpec constants.py SIGNATURE_LENGTH_BYTES; the book's Table 26.4: 52-byte public key, 2,536-byte signature.
            Assert.That(Prod.PublicKeyLength, Is.EqualTo(52), "PROD public key length");
            Assert.That(Prod.SignatureLength, Is.EqualTo(2536), "PROD signature length");
            Assert.That(Test.PublicKeyLength, Is.EqualTo(52), "TEST public key length");
            Assert.That(Test.SignatureLength, Is.EqualTo(4 * (8 * 8 + 7 + 4 * 8) + 12), "TEST signature length");
            Assert.That(Prod.MessageHashLength, Is.EqualTo(6), "PROD message-hash length");
            Assert.That(Test.MessageHashLength, Is.EqualTo(1), "TEST message-hash length");
        }
    }

    /// <summary>Key generation, signing, preparation and verification against the reference, byte for byte.</summary>
    [Test]
    public void TestConfigAgainstReference()
    {
        (ulong Activation, ulong Count)[] intervals = [(0, 256), (0, 1), (37, 50), (200, 100), (16 * 5 + 3, 16 * 7), (250, 6)];
        foreach ((ulong activation, ulong count) in intervals)
        {
            string label = $"leansig test key {activation} {count}";
            LeanSigReferenceRandom referenceRandom = new(label), libraryRandom = new(label);
            (LeanSigReference.PublicKey rpk, LeanSigReference.SecretKey rsk) = LeanSigReference.KeyGen(LeanSigReferenceConfig.Test, activation, Math.Min(count, 256 - activation), referenceRandom);
            (LeanSigPublicKey pk, LeanSigSecretKey sk) = LeanSig.GenerateKey(Test, activation, Math.Min(count, 256 - activation), libraryRandom.Fill, 1 + (int)(activation % 3));
            Assert.That(pk.ToBytes(), Is.EqualTo(LeanSigReference.EncodePublicKey(rpk)), $"TEST public key {label}");
            byte[] skBytes = sk.ToBytes();
            Assert.That(skBytes, Is.EqualTo(LeanSigReference.EncodeSecretKey(rsk)), $"TEST secret key {label}");
            using LeanSigSecretKey? decoded = LeanSigSecretKey.FromBytes(Test, skBytes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded?.ToBytes(), Is.EqualTo(skBytes), "secret key round trip");
                Assert.That(LeanSigPublicKey.FromBytes(Test, pk.ToBytes())!.ToBytes(), Is.EqualTo(pk.ToBytes()), "public key round trip");
            }

            for (int round = 0; ; round++)
            {
                (ulong start, ulong end) = sk.PreparedInterval;
                for (ulong epoch = start; epoch < end; epoch += 7)
                {
                    byte[] message = TestData.Bytes($"{label} message {epoch}", 32);
                    LeanSigReference.Signature rsig = LeanSigReference.Sign(LeanSigReferenceConfig.Test, rsk, epoch, message);
                    LeanSigSignature sig = LeanSig.Sign(sk, epoch, message);
                    byte[] sigBytes = sig.ToBytes();
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(sigBytes, Is.EqualTo(LeanSigReference.EncodeSignature(rsig)), $"TEST signature {label} epoch {epoch}");
                        Assert.That(LeanSig.Verify(pk, epoch, message, sig), Is.True, "verify");
                        Assert.That(LeanSig.Verify(Test, pk.ToBytes(), epoch, message, sigBytes), Is.True, "verify bytes");
                        Assert.That(LeanSigReference.Verify(LeanSigReferenceConfig.Test, rpk, epoch, message, rsig), Is.True, "reference verify");
                        Assert.That(LeanSig.Verify(pk, epoch ^ 1, message, sig), Is.False, "wrong epoch");
                    }
                }
                (ulong activeStart, ulong activeEnd) = sk.ActivationInterval;
                if (end + 16 > activeEnd) break;
                LeanSigReference.AdvancePreparation(LeanSigReferenceConfig.Test, rsk, referenceRandom);
                sk.AdvancePreparation(1 + round % 2);
                Assert.That(sk.ToBytes(), Is.EqualTo(LeanSigReference.EncodeSecretKey(rsk)), $"TEST secret key after preparation {label}");
                _ = activeStart;
            }
            sk.Dispose();
        }
    }

    /// <summary>
    /// The TEST_CONFIG keys of leanSpec packages/testing/src/consensus_testing/test_keys/test_scheme/{0,1}.json,
    /// generated by the specification: the bottom trees recomputed from the PRF key, the top tree rehashed from its
    /// stored lowest layer and padding, the public root, the encodings, and signatures against the reference.
    /// </summary>
    [Test]
    public void FixtureKeys()
    {
        foreach ((string publicHex, string secretHex) in LeanSigTestsVectors.TestSchemeKeys)
        {
            byte[] pkBytes = Convert.FromHexString(publicHex), skBytes = Convert.FromHexString(secretHex);
            LeanSigPublicKey? pk = LeanSigPublicKey.FromBytes(Test, pkBytes);
            using LeanSigSecretKey? sk = LeanSigSecretKey.FromBytes(Test, skBytes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pk, Is.Not.Null, "fixture public key decodes");
                Assert.That(sk, Is.Not.Null, "fixture secret key decodes");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sk!.ToBytes(), Is.EqualTo(skBytes), "fixture secret key re-encodes");
                Assert.That(sk.PublicKey.ToBytes(), Is.EqualTo(pkBytes), "fixture public key from secret key");
            }
            CheckTrees(sk, 1);
            ulong preparedStart = sk.PreparedInterval.Start;
            for (ulong epoch = preparedStart; epoch < preparedStart + 32; epoch += 5)
            {
                byte[] message = TestData.Bytes($"fixture message {epoch}", 32);
                byte[] sig = LeanSig.Sign(sk, epoch, message).ToBytes();
                Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, sig), Is.True, "fixture signature verifies");
                LeanSigReference.SecretKey rsk = ReferenceKey(sk);
                Assert.That(sig, Is.EqualTo(LeanSigReference.EncodeSignature(LeanSigReference.Sign(LeanSigReferenceConfig.Test, rsk, epoch, message))), "fixture signature against reference");
            }
        }
    }

    /// <summary>Rebuilds the prepared bottom trees from the PRF key and rehashes the top tree from its stored layers.</summary>
    private static void CheckTrees(LeanSigSecretKey sk, int threads)
    {
        LeanSigParameters c = sk.Parameters;
        LeanSigHasher hasher = new(c, sk.Parameter);
        foreach ((LeanSigSubTree stored, ulong index) in new[] { (sk.Prepared.Left, sk.LeftBottomTreeIndex), (sk.Prepared.Right, sk.LeftBottomTreeIndex + 1) })
        {
            LeanSigSubTree rebuilt = LeanSigScheme.BuildBottomTree(hasher, sk.PrfKey, index, threads);
            Assert.That(rebuilt.Layers.Length, Is.EqualTo(stored.Layers.Length), "bottom tree layer count");
            for (int i = 0; i < stored.Layers.Length; i++)
                Assert.That(rebuilt.Layers[i].StartIndex == stored.Layers[i].StartIndex && rebuilt.Layers[i].Nodes.AsSpan().SequenceEqual(stored.Layers[i].Nodes), Is.True, $"bottom tree {index} layer {i}");
        }
        CheckTopTree(hasher, sk.TopTree);
        LeanSigLayer[] top = sk.TopTree.Layers;
        ulong w = (ulong)c.LeavesPerBottomTree;
        LeanSigLayer roots = top[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(roots.Node((int)(sk.LeftBottomTreeIndex - roots.StartIndex)).SequenceEqual(sk.Prepared.Left.Root), Is.True, "left root in top tree");
            Assert.That(roots.Node((int)(sk.LeftBottomTreeIndex + 1 - roots.StartIndex)).SequenceEqual(sk.Prepared.Right.Root), Is.True, "right root in top tree");
        }
        _ = w;
    }

    /// <summary>Rehashes every non-padding node of a top tree from the layer below it.</summary>
    internal static void CheckTopTree(LeanSigHasher hasher, LeanSigSubTree topTree)
    {
        LeanSigLayer[] top = topTree.Layers;
        uint[] left = new uint[8], right = new uint[8], parent = new uint[8];
        for (int level = 1; level < top.Length; level++)
        {
            LeanSigLayer below = top[level - 1], layer = top[level];
            for (int n = 0; n < layer.Count; n++)
            {
                ulong index = layer.StartIndex + (ulong)n;
                long childOffset = (long)(2 * index) - (long)below.StartIndex;
                if (childOffset < 0 || childOffset + 1 >= below.Count) continue; // a padding node
                for (int i = 0; i < 8; i++)
                {
                    left[i] = PoseidonTables.ToInternal(below.Nodes[8 * childOffset + i]);
                    right[i] = PoseidonTables.ToInternal(below.Nodes[8 * childOffset + 8 + i]);
                }
                hasher.Node((int)topTree.LowestLayer + level, index, left, right, parent);
                Assert.That(parent.Select(PoseidonTables.FromInternal).SequenceEqual(layer.Nodes.AsSpan(8 * n, 8).ToArray()), Is.True, $"top tree level {level} node {index}");
            }
        }
    }

    /// <summary>The reference's view of a library key (the trees converted to lists).</summary>
    private static LeanSigReference.SecretKey ReferenceKey(LeanSigSecretKey sk)
    {
        static LeanSigReference.SubTree Convert(LeanSigSubTree tree) => new(tree.Depth, tree.LowestLayer,
            tree.Layers.Select(l => new LeanSigReference.Layer(l.StartIndex, Enumerable.Range(0, l.Count).Select(i => l.Node(i).ToArray().Select(v => (ulong)v).ToList()).ToList())).ToList());
        return new LeanSigReference.SecretKey
        {
            PrfKey = sk.PrfKey.ToArray(),
            Parameter = sk.Parameter.Select(v => (ulong)v).ToList(),
            ActivationSlot = sk.ActivationEpoch,
            NumActiveSlots = sk.ActiveEpochs,
            TopTree = Convert(sk.TopTree),
            LeftBottomTreeIndex = sk.LeftBottomTreeIndex,
            LeftBottomTree = Convert(sk.Prepared.Left),
            RightBottomTree = Convert(sk.Prepared.Right),
        };
    }

    [Test]
    public void Failures()
    {
        LeanSigReferenceRandom random = new("leansig failures");
        (LeanSigPublicKey pk, LeanSigSecretKey sk) = LeanSig.GenerateKey(Test, 40, 60, random.Fill);
        (LeanSigPublicKey otherPk, LeanSigSecretKey otherSk) = LeanSig.GenerateKey(Test, 40, 60, random.Fill);
        byte[] pkBytes = pk.ToBytes();
        ulong epoch = sk.PreparedInterval.Start + 9;
        byte[] message = TestData.Bytes("failure message", 32);
        byte[] sig = LeanSig.Sign(sk, epoch, message).ToBytes();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, sig), Is.True, "valid signature");
            Assert.That(LeanSig.Sign(sk, epoch, message).ToBytes().AsSpan().SequenceEqual(sig), Is.True, "signing is deterministic");
        }

        byte[] changed = (byte[])message.Clone();
        changed[31] ^= 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, changed, sig), Is.False, "changed message");
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch + 1, message, sig), Is.False, "changed epoch");
            Assert.That(LeanSig.Verify(Test, pkBytes, Test.Lifetime + epoch, message, sig), Is.False, "epoch beyond the lifetime");
            Assert.That(LeanSig.Verify(Test, otherPk.ToBytes(), epoch, message, sig), Is.False, "wrong key");
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message.AsSpan(0, 31), sig), Is.False, "short message");
        }
        int rhoAt = 4, offset2At = 32, pathAt = 40, hashesAt = 36 + 4 + 32 * Test.LogLifetime;
        foreach (int position in new[] { 0, 1, rhoAt, rhoAt + 13, offset2At, 36, 37, pathAt, pathAt + 100, hashesAt - 1, hashesAt, hashesAt + 50, sig.Length - 1 })
            for (int bit = 0; bit < 8; bit += 3)
            {
                byte[] bad = (byte[])sig.Clone();
                bad[position] ^= (byte)(1 << bit);
                Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, bad), Is.False, $"changed signature byte {position}");
            }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, sig.AsSpan(0, sig.Length - 1)), Is.False, "short signature");
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, [.. sig, 0]), Is.False, "long signature");
            Assert.That(LeanSig.Verify(Test, pkBytes, epoch, message, []), Is.False, "empty signature");
            Assert.That(LeanSig.Verify(Test, pkBytes.AsSpan(0, 51), epoch, message, sig), Is.False, "short public key");
            Assert.That(LeanSig.Verify(Prod, pkBytes, epoch, message, sig), Is.False, "wrong configuration");
        }
        byte[] nonCanonical = (byte[])sig.Clone();
        BitConverter.GetBytes((uint)LeanSigReference.P).CopyTo(nonCanonical, pathAt);
        Assert.That(LeanSigSignature.FromBytes(Test, nonCanonical) is null, Is.True, "element equal to p refused");
        byte[] badPk = (byte[])pkBytes.Clone();
        BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(badPk, 0);
        Assert.That(LeanSigPublicKey.FromBytes(Test, badPk) is null, Is.True, "non-canonical public key refused");

        Assert.That(() => LeanSig.Sign(sk, sk.ActivationInterval.End, message), Throws.InstanceOf<ArgumentOutOfRangeException>(), "epoch after the activation interval");
        Assert.That(() => LeanSig.Sign(sk, sk.ActivationInterval.Start - 1, message), Throws.InstanceOf<ArgumentOutOfRangeException>(), "epoch before the activation interval");
        Assert.That(() => LeanSig.Sign(sk, epoch, message.AsSpan(0, 16)), Throws.InstanceOf<ArgumentException>(), "short message to sign");
        if (sk.PreparedInterval.End < sk.ActivationInterval.End)
            Assert.That(() => LeanSig.Sign(sk, sk.PreparedInterval.End, message), Throws.InstanceOf<InvalidOperationException>(), "epoch outside the prepared interval");
        Assert.That(() => LeanSig.GenerateKey(Test, 200, 57), Throws.InstanceOf<ArgumentOutOfRangeException>(), "interval beyond the lifetime");
        byte[] skBytes = sk.ToBytes();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSigSecretKey.FromBytes(Test, skBytes.AsSpan(0, skBytes.Length - 1)) is null, Is.True, "truncated secret key");
            Assert.That(LeanSigSecretKey.FromBytes(Prod, skBytes) is null, Is.True, "secret key of another configuration");
        }
        // Bottom trees so far beyond the lifetime that their first epochs are the same 64-bit numbers again. The
        // index of a tree is in the key on its own (the left one) and as the position of the root, which is the
        // last 44 bytes of a tree: position, offset, node.
        ulong beyond = sk.LeftBottomTreeIndex + (1UL << (64 - Test.LogLifetime / 2));
        byte[] badSk = (byte[])skBytes.Clone();
        BitConverter.GetBytes(beyond).CopyTo(badSk, 72);
        BitConverter.GetBytes(beyond).CopyTo(badSk, skBytes.Length - sk.Prepared.Right.SerializedLength - 44);
        BitConverter.GetBytes(beyond + 1).CopyTo(badSk, skBytes.Length - 44);
        Assert.That(LeanSigSecretKey.FromBytes(Test, badSk) is null, Is.True, "secret key with bottom trees beyond the lifetime");
        // The activation interval may end with the two prepared bottom trees, not inside them: a key that has moved
        // on by one tree, with the length of its interval (8 bytes at 60) cut down to that.
        otherSk.AdvancePreparation();
        byte[] advanced = otherSk.ToBytes();
        ulong perTree = (ulong)Test.LeavesPerBottomTree, activation = otherSk.ActivationInterval.Start;
        foreach ((ulong trees, bool valid) in new[] { (otherSk.LeftBottomTreeIndex + 2, true), (otherSk.LeftBottomTreeIndex + 1, false) })
        {
            BitConverter.GetBytes(trees * perTree - activation).CopyTo(advanced, 60);
            using LeanSigSecretKey? cut = LeanSigSecretKey.FromBytes(Test, advanced);
            Assert.That(cut is not null, Is.EqualTo(valid), $"secret key whose activation interval ends after bottom tree {trees - 1}");
        }
        sk.Dispose();
        Assert.That(() => LeanSig.Sign(sk, epoch, message), Throws.InstanceOf<ObjectDisposedException>(), "disposed key");
        otherSk.Dispose();
    }

    /// <summary>
    /// PROD_CONFIG: the smallest key (two bottom trees, 131,072 epochs) with one and several threads, against the
    /// reference: sampled leaves, every tree layer rehashed from the leaves, signatures byte for byte.
    /// </summary>
    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void ProdAgainstReference()
    {
        LeanSigReferenceRandom referenceRandom = new("leansig prod key"), libraryRandom = new("leansig prod key"), threadedRandom = new("leansig prod key");
        ulong activation = 3 * 65536 + 5;
        (LeanSigPublicKey pk, LeanSigSecretKey sk) = LeanSig.GenerateKey(Prod, activation, 1000, libraryRandom.Fill);
        (LeanSigPublicKey pk2, LeanSigSecretKey sk2) = LeanSig.GenerateKey(Prod, activation, 1000, threadedRandom.Fill, Environment.ProcessorCount);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sk2.ToBytes(), Is.EqualTo(sk.ToBytes()), "PROD keys do not depend on the number of threads");
            Assert.That(pk2.ToBytes(), Is.EqualTo(pk.ToBytes()), "PROD public keys do not depend on the number of threads");
        }
        sk2.Dispose();

        // The reference draws the same parameter and PRF key; check leaves directly and the trees from the leaves.
        List<ulong> parameter = referenceRandom.Elements(5);
        byte[] prfKey = new byte[32];
        referenceRandom.Fill(prfKey);
        Assert.That(parameter.Select(v => (uint)v).SequenceEqual(sk.Parameter) && prfKey.AsSpan().SequenceEqual(sk.PrfKey), Is.True, "PROD parameter and PRF key");
        LeanSigReferenceConfig rc = LeanSigReferenceConfig.Prod;
        ulong first = sk.LeftBottomTreeIndex * 65536;
        foreach (ulong offset in new ulong[] { 0, 1, 15, 16, 4097, 65535, 65536, 65537, 131071 })
        {
            ulong epoch = first + offset;
            LeanSigSubTree tree = offset < 65536 ? sk.Prepared.Left : sk.Prepared.Right;
            List<ulong> leaf = LeanSigReference.Leaf(rc, prfKey, parameter, epoch);
            Assert.That(tree.Layers[0].Node((int)(offset % 65536)).ToArray().SequenceEqual(leaf.Select(v => (uint)v)), Is.True, $"PROD leaf {epoch}");
        }
        LeanSigReferenceRandom unused = new("unused");
        foreach ((LeanSigSubTree tree, ulong index) in new[] { (sk.Prepared.Left, sk.LeftBottomTreeIndex), (sk.Prepared.Right, sk.LeftBottomTreeIndex + 1) })
        {
            List<List<ulong>> leaves = Enumerable.Range(0, 65536).Select(i => tree.Layers[0].Node(i).ToArray().Select(v => (ulong)v).ToList()).ToList();
            LeanSigReference.SubTree rebuilt = LeanSigReference.NewBottomTree(rc, 32, index, parameter, leaves, unused);
            for (int level = 0; level < rebuilt.Layers.Count; level++)
                Assert.That(rebuilt.Layers[level].StartIndex == tree.Layers[level].StartIndex
                    && rebuilt.Layers[level].Nodes.SelectMany(n => n).Select(v => (uint)v).SequenceEqual(tree.Layers[level].Nodes), Is.True, $"PROD bottom tree {index} level {level}");
        }
        CheckTrees(sk, Environment.ProcessorCount);

        LeanSigReference.SecretKey rsk = ReferenceKey(sk);
        LeanSigReference.PublicKey rpk = new(pk.Root.Select(v => (ulong)v).ToList(), parameter);
        foreach (ulong offset in new ulong[] { 0, 1, 777, 65535, 65536, 131071 })
        {
            ulong epoch = first + offset;
            byte[] message = TestData.Bytes($"prod message {epoch}", 32);
            byte[] sig = LeanSig.Sign(sk, epoch, message).ToBytes();
            LeanSigReference.Signature rsig = LeanSigReference.Sign(rc, rsk, epoch, message);
            Assert.That(sig, Is.EqualTo(LeanSigReference.EncodeSignature(rsig)), $"PROD signature at {epoch}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sig.Length, Is.EqualTo(2536), "PROD signature length");
                Assert.That(LeanSig.Verify(Prod, pk.ToBytes(), epoch, message, sig), Is.True, "PROD verify");
                Assert.That(LeanSigReference.Verify(rc, rpk, epoch, message, rsig), Is.True, "PROD reference verify");
            }
            sig[100] ^= 4;
            Assert.That(LeanSig.Verify(Prod, pk.ToBytes(), epoch, message, sig), Is.False, "PROD changed signature");
        }
        sk.Dispose();
    }

    /// <summary>The single-state AVX-512 permutation against the scalar one: random states and edge values.</summary>
    [Test]
    public void SingleStateVector()
    {
        if (!LeanSigPoseidonSingle.IsSupported)
            Assert.Ignore("No AVX-512: the single-state vector permutation is not tested.");
        Random random = new(31);
        uint[] edges = [0, 1, 2, LeanSigField.P - 1, LeanSigField.P - 2, LeanSigField.P / 2];
        uint[] a = new uint[24], b = new uint[24];
        for (int n = 0; n < 200_000; n++)
        {
            for (int i = 0; i < 24; i++)
                a[i] = n < 200 ? edges[(n + i * (n / 6 + 1)) % edges.Length] : (uint)random.NextInt64(0, LeanSigField.P);
            a.CopyTo(b, 0);
            LeanSigPoseidon.Permute24Scalar(a);
            LeanSigPoseidonSingle.Permute24(b);
            Assert.That(a.AsSpan().SequenceEqual(b), Is.True, "single-state vector width 24 against scalar");
        }
    }

    /// <summary>The digit-sum shortcut of Decode against the decoding written as the specification has it.</summary>
    [Test]
    public void DecodeShortcut()
    {
        Random random = new(23);
        foreach (LeanSigParameters c in new[] { Test, Prod })
        {
            LeanSigHasher hasher = new(c, new uint[5]);
            int m = c.MessageHashLength;
            uint[] hash = new uint[m];
            byte[] fast = new byte[c.Dimension], general = new byte[c.Dimension];
            int accepted = 0;
            const int iterations = 400_000;
            for (int n = 0; n < iterations; n++)
            {
                for (int i = 0; i < m; i++)
                    hash[i] = (n % 97) switch
                    {
                        0 => LeanSigField.P - 1 - (uint)random.Next(2),
                        1 => (uint)random.Next(127),
                        // Digits near the target: 127 times an octal number with digits around the target mean, plus a remainder.
                        < 70 => (uint)(127 * OctalNear(random, c.TargetSum, c.Dimension) + (ulong)random.Next(127)),
                        _ => (uint)random.NextInt64(0, LeanSigField.P),
                    };
                bool a = hasher.Decode(hash, fast), b = hasher.DecodeGeneral(hash, general);
                Assert.That(a, Is.EqualTo(b), $"{c} decode shortcut result");
                if (a) { accepted++; Assert.That(fast.AsSpan().SequenceEqual(general), Is.True, $"{c} decode shortcut digits"); }
            }
            Assert.That(accepted > 20, Is.True, $"{c} decode shortcut accepted some codewords ({accepted})");
        }
    }

    /// <summary>An eight-digit octal number whose digits are near target / dimension, so that sums land near the target.</summary>
    private static ulong OctalNear(Random random, int target, int dimension)
    {
        ulong q = 0;
        double mean = (double)target / dimension;
        for (int z = 0; z < 8; z++) q = q * 8 + (ulong)Math.Clamp((int)Math.Round(mean + 2 * random.NextDouble() - 1), 0, 7);
        return q;
    }

    /// <summary>maxDegreeOfParallelism: zero or less means all processors; keys never depend on it.</summary>
    [Test]
    public void ThreadRule()
    {
        byte[] reference = [];
        foreach (int threads in new[] { 1, 0, -1, 3 })
        {
            LeanSigReferenceRandom random = new("leansig thread rule");
            (LeanSigPublicKey _, LeanSigSecretKey sk) = LeanSig.GenerateKey(Test, 0, 100, random.Fill, threads);
            sk.AdvancePreparation(threads);
            byte[] bytes = sk.ToBytes();
            if (threads == 1) reference = bytes;
            else Assert.That(bytes, Is.EqualTo(reference), $"keys with maxDegreeOfParallelism {threads}");
            sk.Dispose();
        }
    }

    [Test]
    public void ProdExcerpt() => LeanSigTestsVectors.CheckProdExcerpt();

    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void ProdExcerptBottomTrees() => LeanSigTestsVectors.CheckProdBottomTrees();

    [Test]
    public void BatchVerification() => BatchVerification(Test, 3, 24);

    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void ProdBatchVerification() => BatchVerification(Prod, 2, 12);

    /// <summary>
    /// VerifyBatch against the single verifier: batches of several sizes (not multiples of sixteen too) mixing valid
    /// signatures with every kind of invalid one; shared key, epoch and message; one, two and all threads.
    /// </summary>
    private static void BatchVerification(LeanSigParameters c, int keys, int signaturesPerKey)
    {
        LeanSigReferenceRandom random = new($"leansig batch {c}");
        (LeanSigPublicKey PublicKey, LeanSigSecretKey SecretKey)[] pairs = Enumerable.Range(0, keys).Select(_ => LeanSig.GenerateKey(c, 0, 2 * (ulong)c.LeavesPerBottomTree, random.Fill, 0)).ToArray();
        List<(byte[] Pk, ulong Epoch, byte[] Message, byte[] Sig)> items = [];
        Random pick = new(5);
        for (int n = 0; n < keys * signaturesPerKey; n++)
        {
            (LeanSigPublicKey pk, LeanSigSecretKey sk) = pairs[n % keys];
            ulong epoch = sk.PreparedInterval.Start + (ulong)pick.Next(0, 2 * c.LeavesPerBottomTree);
            byte[] message = TestData.Bytes($"batch {c} {n}", 32);
            byte[] sig = LeanSig.Sign(sk, epoch, message).ToBytes();
            byte[] pkBytes = pk.ToBytes();
            switch (n % 11)
            {
                case 3: message[pick.Next(32)] ^= 1; break;
                case 5: sig[pick.Next(sig.Length)] ^= (byte)(1 << pick.Next(8)); break;
                case 6: epoch ^= 1; break;
                case 7: pkBytes = pairs[(n + 1) % keys].PublicKey.ToBytes(); break;
                case 8: BitConverter.GetBytes(LeanSigField.P).CopyTo(sig, 40 + 4 * pick.Next(8 * c.LogLifetime)); break;
                case 9: BitConverter.GetBytes(0xFFFFFFFFu).CopyTo(pkBytes, 4 * pick.Next(13)); break;
                case 10: if (n % 2 == 0) epoch += c.Lifetime; else BitConverter.GetBytes(77u).CopyTo(sig, 0); break;
            }
            items.Add((pkBytes, epoch, message, sig));
        }
        bool[] expected = items.Select(t => LeanSig.Verify(c, t.Pk, t.Epoch, t.Message, t.Sig)).ToArray();
        Assert.That(expected.Count(v => v) > items.Count / 3 && expected.Count(v => !v) > items.Count / 4, Is.True, $"{c} batch has valid and invalid signatures");

        foreach (int size in new[] { 1, 2, 15, 16, 17, 33, items.Count })
            foreach (int start in new[] { 0, 5 })
            {
                if (start + size > items.Count) continue;
                (byte[] Pk, ulong Epoch, byte[] Message, byte[] Sig)[] slice = items.Skip(start).Take(size).ToArray();
                byte[] pks = slice.SelectMany(t => t.Pk).ToArray(), messages = slice.SelectMany(t => t.Message).ToArray(), sigs = slice.SelectMany(t => t.Sig).ToArray();
                ulong[] epochs = slice.Select(t => t.Epoch).ToArray();
                foreach (int threads in new[] { 1, 2, 0 })
                {
                    bool[] results = new bool[size];
                    LeanSig.VerifyBatch(c, pks, epochs, messages, sigs, results, threads);
                    Assert.That(results.AsSpan().SequenceEqual(expected.AsSpan(start, size)), Is.True, $"{c} batch of {size} from {start}, {threads} threads");
                }
            }

        // Shared key, epoch and message: copies of one signature, two of them altered.
        (LeanSigPublicKey pk0, LeanSigSecretKey sk0) = pairs[0];
        ulong sharedEpoch = sk0.PreparedInterval.Start + 3;
        byte[] sharedMessage = TestData.Bytes($"batch {c} shared", 32);
        byte[] one = LeanSig.Sign(sk0, sharedEpoch, sharedMessage).ToBytes();
        int count = 19;
        byte[] copies = new byte[count * one.Length];
        for (int k = 0; k < count; k++) one.CopyTo(copies, k * one.Length);
        copies[3 * one.Length + 100] ^= 2;
        copies[17 * one.Length + one.Length - 1] ^= 2;
        byte[] key = pk0.ToBytes();
        bool[] shared = new bool[count];
        LeanSig.VerifyBatch(c, key, [sharedEpoch], sharedMessage, copies, shared);
        for (int k = 0; k < count; k++)
            Assert.That(shared[k], Is.EqualTo(LeanSig.Verify(c, key, sharedEpoch, sharedMessage, copies.AsSpan(k * one.Length, one.Length))), $"{c} shared batch entry {k}");
        Assert.That(shared.Count(v => v), Is.EqualTo(count - 2), $"{c} shared batch valid count");
        LeanSig.VerifyBatch(c, key, [sharedEpoch + 1], sharedMessage, copies, shared);
        Assert.That(shared.Any(v => v), Is.False, $"{c} shared batch, wrong epoch");
        Assert.That(() => LeanSig.VerifyBatch(c, key, [sharedEpoch], sharedMessage, copies.AsSpan(1), new bool[count]), Throws.InstanceOf<ArgumentException>(), "batch signature length");
        Assert.That(() => LeanSig.VerifyBatch(c, key.AsSpan(1), [sharedEpoch], sharedMessage, copies, new bool[count]), Throws.InstanceOf<ArgumentException>(), "batch key length");
        Assert.That(() => LeanSig.VerifyBatch(c, key, [sharedEpoch, sharedEpoch], sharedMessage, copies, new bool[count]), Throws.InstanceOf<ArgumentException>(), "batch epoch count");
        Assert.That(() => LeanSig.VerifyBatch(c, key, [sharedEpoch], sharedMessage.AsSpan(1), copies, new bool[count]), Throws.InstanceOf<ArgumentException>(), "batch message length");
        ulong[] sharedEpochs = [sharedEpoch];
        foreach (byte[] input in new[] { key, sharedMessage, copies })
            Assert.That(() => LeanSig.VerifyBatch(c, key, sharedEpochs, sharedMessage, copies, MemoryMarshal.Cast<byte, bool>(input.AsSpan(0, count))),
                Throws.InstanceOf<ArgumentException>(), "results overlap an input");
        Assert.That(() => LeanSig.VerifyBatch(c, key, sharedEpochs, sharedMessage, one, MemoryMarshal.Cast<ulong, bool>(sharedEpochs.AsSpan())[..1]),
            Throws.InstanceOf<ArgumentException>(), "results overlap the epochs");
        LeanSig.VerifyBatch(c, [], [], [], [], []);
        foreach ((LeanSigPublicKey _, LeanSigSecretKey sk) in pairs) sk.Dispose();
    }
}
