// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Primitives;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>
/// The schemes of the Primitives module against PrimitivesReference (a second implementation with BouncyCastle's Keccak-256, one hash at a
/// time, written from the definitions), byte for byte, plus the properties that make each scheme what it is.
/// </summary>
/// <remarks>
/// The Python programs of the book (experiments/hash-sigs) were not used for vectors: they use SHA-256 with a different layout
/// (no public parameter, no fixed tweak, one construction per scheme), and this module is built on Keccak-256 with one tweakable hash.
/// </remarks>
[Parallelizable(ParallelScope.All)]
public class PrimitivesTests
{
    private static readonly byte[] Seed = TestData.Bytes("primitives seed", 32);

    private static readonly (PrimitivesContext Context, PrimitivesReference.Setting Setting)[] Settings = Build(
        (32, 32), (32, 16), (16, 32), (16, 16));

    private static (PrimitivesContext, PrimitivesReference.Setting)[] Build(params (int P, int N)[] shapes) =>
        shapes.Select(shape =>
        {
            byte[] p = TestData.Bytes($"public parameter {shape.P} {shape.N}", shape.P);
            return (new PrimitivesContext(p, shape.N), new PrimitivesReference.Setting(p, shape.N));
        }).ToArray();

    private static readonly KeyAddress[] Addresses = [default, new(7, 12345)];

    private static byte[] Message(int i) => TestData.Bytes($"message {i}", i switch { 0 => 0, 1 => 1, 2 => 135, 3 => 136, _ => 20 + 61 * i });

    private static byte[] Flip(byte[] bytes, int position)
    {
        byte[] copy = (byte[])bytes.Clone();
        copy[position] ^= (byte)(1 << (position % 8));
        return copy;
    }

    [Test]
    public void Context()
    {
        Assert.That(() => new PrimitivesContext(new byte[24]), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => new PrimitivesContext(new byte[32], 24), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(PrimitivesContext.Default.N, Is.EqualTo(32));
        Assert.That(() => Lamport.GenerateKey(PrimitivesContext.Default, new byte[31], new byte[32]), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => Lamport.GenerateKey(PrimitivesContext.Default, Seed, new byte[31]), Throws.InstanceOf<ArgumentException>());
        Assert.That(() => Wots.SignatureLength(PrimitivesContext.Default, 8), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => new TargetSumParameters(10, 3, 5), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => new TargetSumParameters(10, 4, 31), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => new ForestParameters(0, 4), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    /// <summary>
    /// Runs the common checks of a one-time or few-time scheme: key and signature equal to the reference for several messages and
    /// addresses, acceptance, and rejection of every kind of change.
    /// </summary>
    private static void Compare(string name, PrimitivesContext context, int signatureLength,
        Func<KeyAddress, byte[]> generate, Func<byte[], KeyAddress, byte[]> sign, Func<byte[], byte[], byte[], KeyAddress, bool> verify,
        Func<KeyAddress, byte[]> referenceKey, Func<byte[], KeyAddress, byte[]> referenceSign, Func<byte[], byte[], byte[], KeyAddress, bool> referenceVerify,
        int messages = 4, bool changes = true)
    {
        foreach (KeyAddress address in Addresses)
        {
            byte[] publicKey = generate(address);
            Assert.That(publicKey, Is.EqualTo(referenceKey(address)), $"{name}: public key at {address}");
            Assert.That(publicKey.Length, Is.EqualTo(context.N), $"{name}: public key length");
            for (int m = 0; m < messages; m++)
            {
                byte[] message = Message(m), signature = sign(message, address);
                Assert.That(signature.Length, Is.EqualTo(signatureLength), $"{name}: signature length");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(signature, Is.EqualTo(referenceSign(message, address)), $"{name}: signature {m} at {address}");
                    Assert.That(verify(publicKey, message, signature, address), Is.True, $"{name}: verifies");
                    Assert.That(referenceVerify(publicKey, message, signature, address), Is.True, $"{name}: the reference verifies it");
                }
                if (!changes || m > 1) continue;

                Assert.That(verify(publicKey, Message(m + 10), signature, address), Is.False, $"{name}: other message");
                if (message.Length > 0) Assert.That(verify(publicKey, Flip(message, message.Length / 2), signature, address), Is.False, $"{name}: message bit");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(verify(publicKey, message, signature, new KeyAddress(address.Tree, address.Index + 1)), Is.False, $"{name}: other key index");
                    Assert.That(verify(publicKey, message, signature, new KeyAddress(address.Tree + 1, address.Index)), Is.False, $"{name}: other tree");
                    Assert.That(verify(publicKey, message, signature[..^1], address), Is.False, $"{name}: short signature");
                    Assert.That(verify(publicKey, message, [.. signature, 0], address), Is.False, $"{name}: long signature");
                    Assert.That(verify(publicKey[..^1], message, signature, address), Is.False, $"{name}: short key");
                }
                for (int i = 0; i < publicKey.Length; i += 5) Assert.That(verify(Flip(publicKey, i), message, signature, address), Is.False, $"{name}: key byte {i}");
                int step = Math.Max(1, signature.Length / 40);
                for (int i = 0; i < signature.Length; i += step)
                    Assert.That(verify(publicKey, message, Flip(signature, i), address), Is.False, $"{name}: signature byte {i}");
                Assert.That(verify(publicKey, message, Flip(signature, signature.Length - 1), address), Is.False, $"{name}: last signature byte");
            }
        }
    }

    [Test]
    public void Lamports()
    {
        foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in Settings)
        {
            PrimitivesReference.OneTime reference = PrimitivesReference.Lamport(setting, Seed);
            Compare($"Lamport n={context.N} P={context.PublicParameter.Length}", context, Lamport.SignatureLength(context),
                a => { byte[] pk = new byte[context.N]; Lamport.GenerateKey(context, Seed, pk, a); return pk; },
                (m, a) => { byte[] s = new byte[Lamport.SignatureLength(context)]; Lamport.Sign(context, Seed, m, s, a); return s; },
                (pk, m, s, a) => Lamport.Verify(context, pk, m, s, a),
                a => reference.PublicKey(a.Tree, a.Index), (m, a) => reference.Sign(m, a.Tree, a.Index), (pk, m, s, a) => reference.Verify(pk, m, s, a.Tree, a.Index),
                messages: 3, changes: ReferenceEquals(context, Settings[0].Context));
        }
    }

    [Test]
    public void Winternitz()
    {
        foreach (bool plus in new[] { false, true })
            foreach (int w in new[] { 4, 16, 256 })
                foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in Settings)
                {
                    PrimitivesReference.OneTime reference = PrimitivesReference.Winternitz(setting, Seed, w, plus);
                    string name = $"{(plus ? "WOTS+" : "WOTS")} w={w} n={context.N} P={context.PublicParameter.Length}";
                    int length = plus ? WotsPlus.SignatureLength(context, w) : Wots.SignatureLength(context, w);
                    Assert.That(length, Is.EqualTo(context.N * (w switch { 4 => 133, 16 => 67, _ => 34 })), $"{name}: L chains");
                    Compare(name, context, length,
                        a => { byte[] pk = new byte[context.N]; if (plus) WotsPlus.GenerateKey(context, w, Seed, pk, a); else Wots.GenerateKey(context, w, Seed, pk, a); return pk; },
                        (m, a) => { byte[] s = new byte[length]; if (plus) WotsPlus.Sign(context, w, Seed, m, s, a); else Wots.Sign(context, w, Seed, m, s, a); return s; },
                        (pk, m, s, a) => plus ? WotsPlus.Verify(context, w, pk, m, s, a) : Wots.Verify(context, w, pk, m, s, a),
                        a => reference.PublicKey(a.Tree, a.Index), (m, a) => reference.Sign(m, a.Tree, a.Index), (pk, m, s, a) => reference.Verify(pk, m, s, a.Tree, a.Index));
                }

        // The plain and the tweaked chains give different keys (the tweak per step is the whole difference).
        byte[] plain = new byte[32], tweaked = new byte[32];
        Wots.GenerateKey(PrimitivesContext.Default, 16, Seed, plain);
        WotsPlus.GenerateKey(PrimitivesContext.Default, 16, Seed, tweaked);
        Assert.That(plain.AsSpan().SequenceEqual(tweaked), Is.False, "WOTS and WOTS+ differ");

        // The digits and the checksum, against the reference; and the property the checksum is for.
        Random random = new(5);
        PrimitivesReference.Setting s = Settings[0].Setting;
        foreach (int w in new[] { 4, 16, 256 })
        {
            int bits = (int)Math.Log2(w), len1 = 256 / bits, count = Wots.ChainCount(w);
            int[] digits = new int[count];
            for (int trial = 0; trial < 200; trial++)
            {
                byte[] digest = new byte[32];
                random.NextBytes(digest);
                Wots.Encode(w, digest, digits);
                Assert.That(digits.AsSpan().SequenceEqual(PrimitivesReference.WotsDigits(w, digest)), Is.True, $"w={w}: digits equal to the reference");

                // Raise one message digit by one step: the new code word is not above the old one in every place.
                int position = random.Next(len1);
                if (digits[position] == w - 1) continue;
                byte[] raised = (byte[])digest.Clone();
                for (int b = 0; b < bits; b++)
                {
                    int bit = position * bits + b, value = digits[position] + 1;
                    int on = value >> (bits - 1 - b) & 1;
                    raised[bit / 8] = (byte)(raised[bit / 8] & ~(0x80 >> (bit % 8)) | on * (0x80 >> (bit % 8)));
                }
                int[] other = new int[count];
                Wots.Encode(w, raised, other);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(other[position], Is.EqualTo(digits[position] + 1), "raised digit");
                    Assert.That(Enumerable.Range(0, len1).All(j => other[j] >= digits[j]), Is.True, "the message digits dominate the old ones");
                    Assert.That(Enumerable.Range(len1, count - len1).Any(j => other[j] < digits[j]), Is.True, "a checksum digit is lower, so a chain would have to run backwards");
                }
            }
        }

        // The forgery itself with the reference chains: from the signature of digits d, advance one chain to forge digits d + e_i.
        foreach (bool plus in new[] { false, true })
        {
            const int w = 16;
            byte[] digest = TestData.Bytes("forgery digest", 32);
            int[] d = PrimitivesReference.WotsDigits(w, digest), forged = (int[])d.Clone();
            int len1 = 64, i = Array.FindIndex(d, 0, len1, x => x < w - 1);
            forged[i]++;
            int[] code2 = PrimitivesReference.WotsDigits(w, ToDigest(forged[..len1]));
            Assert.That(code2[..len1].SequenceEqual(forged[..len1]), Is.True, "digest of the forged digits");
            byte[] Sk(int chain) => PrimitivesReference.Prf(s, Seed, PrimitivesReference.T(0x02, 0, chain, 0, 0, 0));
            List<byte[]> attacker = [], realEnds = [], forgedEnds = [];
            for (int j = 0; j < d.Length; j++)
            {
                byte[] value = PrimitivesReference.Walk(s, plus, 0, 0, j, Sk(j), 0, d[j]);
                // The attacker walks forward where the new digit is larger and cannot go back where it is smaller.
                attacker.Add(code2[j] >= d[j] ? PrimitivesReference.Walk(s, plus, 0, 0, j, value, d[j], code2[j] - d[j]) : value);
                realEnds.Add(PrimitivesReference.Walk(s, plus, 0, 0, j, value, d[j], w - 1 - d[j]));
                forgedEnds.Add(PrimitivesReference.Walk(s, plus, 0, 0, j, attacker[j], code2[j], w - 1 - code2[j]));
            }
            int kind = plus ? 0x24 : 0x22;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(PrimitivesReference.Tree(s, kind, 0, 0, 0, realEnds).AsSpan().SequenceEqual(PrimitivesReference.Tree(s, kind, 0, 0, 0, forgedEnds)), Is.False, "with the checksum the forged signature does not lead to the public key");
                Assert.That(PrimitivesReference.Tree(s, kind, 0, 0, 0, realEnds[..len1]).AsSpan().SequenceEqual(PrimitivesReference.Tree(s, kind, 0, 0, 0, forgedEnds[..len1])), Is.True, "without the checksum chains the forged signature leads to the public key");
            }
        }
    }

    private static byte[] ToDigest(int[] nibbles)
    {
        byte[] digest = new byte[32];
        for (int i = 0; i < nibbles.Length; i += 2) digest[i / 2] = (byte)(nibbles[i] << 4 | nibbles[i + 1]);
        return digest;
    }

    [Test]
    public void TargetSums()
    {
        TargetSumParameters[] all = [TargetSumParameters.V58, TargetSumParameters.V64, new(12, 4, 20), new(20, 16, 160), new(9, 8, 30), new(40, 2, 24)];
        foreach (TargetSumParameters p in all)
            foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in p.Dimension > 30 ? Settings[..2] : Settings)
            {
                PrimitivesReference.OneTime reference = PrimitivesReference.TargetSum(setting, Seed, p.Dimension, p.Base, p.TargetSum);
                int length = TargetSum.SignatureLength(context, p);
                Assert.That(length, Is.EqualTo(16 + p.Dimension * context.N), "target sum signature length");
                Compare($"target sum v={p.Dimension} b={p.Base} T={p.TargetSum} n={context.N} P={context.PublicParameter.Length}", context, length,
                    a => { byte[] pk = new byte[context.N]; TargetSum.GenerateKey(context, p, Seed, pk, a); return pk; },
                    (m, a) => { byte[] s = new byte[length]; TargetSum.Sign(context, p, Seed, m, s, a); return s; },
                    (pk, m, s, a) => TargetSum.Verify(context, p, pk, m, s, a),
                    a => reference.PublicKey(a.Tree, a.Index), (m, a) => reference.Sign(m, a.Tree, a.Index), (pk, m, s, a) => reference.Verify(pk, m, s, a.Tree, a.Index),
                    messages: p.TargetSum > 100 ? 2 : 4, changes: p.Dimension <= 20 || ReferenceEquals(context, Settings[0].Context));
            }

        // A signature always has the target sum; walking one chain forward changes the digits' sum, so the sum check rejects it.
        PrimitivesContext c = PrimitivesContext.Default;
        TargetSumParameters t = TargetSumParameters.V58;
        byte[] pk58 = new byte[32], sig = new byte[TargetSum.SignatureLength(c, t)];
        TargetSum.GenerateKey(c, t, Seed, pk58);
        for (int m = 0; m < 5; m++)
        {
            byte[] message = Message(m + 20);
            TargetSum.Sign(c, t, Seed, message, sig);

            byte[] digest = DigestOf(message, sig[..16], t.DigestLength);
            int[] digits = new int[t.Dimension];
            TargetSum.Encode(t, digest, digits);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(digits.Sum(), Is.EqualTo(t.TargetSum), "digits add up to the target");
                Assert.That(digits.AsSpan().SequenceEqual(PrimitivesReference.TargetSumDigits(t.Dimension, t.Base, digest)), Is.True, "digits equal to the reference");
            }

            // Raising digit i by one: the forged chain value is one step further (computable by anyone), the sum is target + 1.
            int i = Array.FindIndex(digits, x => x < t.Base - 1);
            byte[] chainValue = sig[(16 + 32 * i)..(16 + 32 * (i + 1))];
            byte[] further = PrimitivesReference.TargetSumWalk(new PrimitivesReference.Setting(new byte[32], 32), 0, 0, i, chainValue, digits[i], 1);
            byte[] forged = (byte[])sig.Clone();
            further.CopyTo(forged, 16 + 32 * i);
            Assert.That(TargetSum.Verify(c, t, pk58, message, forged), Is.False, "forward-walked chain is rejected");
            digits[i]++;
            Assert.That(digits.Sum(), Is.EqualTo(t.TargetSum + 1), "the forged digits would have sum target + 1");
        }
    }

    private static byte[] DigestOf(byte[] message, byte[] randomizer, int length)
    {
        PrimitivesReference.Setting s = new(new byte[32], 32);
        return PrimitivesReference.Digest(s, 0, 0, randomizer, message, length);
    }

    [Test]
    public void Forests()
    {
        foreach ((bool fors, ForestParameters p) in new (bool, ForestParameters)[]
        {
            (false, new(6, 8)), (false, new(10, 12)), (false, new(1, 3)), (false, new(8, 40)),
            (true, new(4, 6)), (true, new(6, 10)), (true, new(3, 9)), (true, new(1, 2)), (true, new(8, 33)),
        })
            foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in Settings[..3])
                CompareForest(fors, p, context, setting, messages: 3, changes: p.A * p.K >= 24);

        // A few-time key signs several messages; the indices are those of the reference; a signature for other parameters is refused.
        PrimitivesContext c = PrimitivesContext.Default;
        ForestParameters small = new(5, 7);
        byte[] pk1 = new byte[32], pk2 = new byte[32], signature = new byte[Fors.SignatureLength(c, small)];
        Fors.GenerateKey(c, small, Seed, pk1);
        for (int m = 0; m < 6; m++)
        {
            Fors.Sign(c, small, Seed, Message(m), signature);
            Assert.That(Fors.Verify(c, small, pk1, Message(m), signature), Is.True, "FORS signs several messages");
        }
        Assert.That(Fors.Verify(c, new ForestParameters(5, 6), pk1, Message(5), signature), Is.False, "other parameters");
        Hors.GenerateKey(c, small, Seed, pk2);
        Assert.That(pk1.AsSpan().SequenceEqual(pk2), Is.False, "HORS and FORS keys differ");
        Random random = new(11);
        int[] indices = new int[7];
        for (int trial = 0; trial < 100; trial++)
        {
            byte[] digest = new byte[5];
            random.NextBytes(digest);
            Fors.Indices(small, digest, indices);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(indices.AsSpan().SequenceEqual(PrimitivesReference.ForestIndices(5, 7, digest)), Is.True, "indices equal to the reference");
                Assert.That(indices.All(x => x is >= 0 and < 32), Is.True, "indices in range");
            }
        }
    }

    /// <summary>Taller trees, and trees that do not fit in one group of the builder (more than 8 MB per tree): a = 17, k = 3.</summary>
    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void LargeForests()
    {
        (PrimitivesContext c32, PrimitivesReference.Setting setting32) = Settings[0];
        CompareForest(true, new(12, 14), c32, setting32, messages: 1, changes: false);
        CompareForest(false, new(14, 22), c32, setting32, messages: 1, changes: false);

        ForestParameters big = new(17, 3);
        byte[] pk = new byte[32], bigSignature = new byte[Fors.SignatureLength(c32, big)];
        Fors.GenerateKey(c32, big, Seed, pk);
        Assert.That(pk, Is.EqualTo(PrimitivesReference.ForestPublicKey(setting32, Seed, true, 17, 3, 0, 0)), "FORS with several groups: key");
        Fors.Sign(c32, big, Seed, Message(1), bigSignature);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bigSignature, Is.EqualTo(PrimitivesReference.ForestSign(setting32, Seed, true, 17, 3, Message(1), 0, 0)), "FORS with several groups: signature");
            Assert.That(Fors.Verify(c32, big, pk, Message(1), bigSignature), Is.True, "FORS with several groups: verify");
        }
    }

    /// <summary>
    /// The message digests under eight randomizers: hashed at once, and one after another as for a message too long
    /// for that, against the reference.
    /// </summary>
    [Test]
    public void EightDigests()
    {
        const int randomizerLength = TargetSumParameters.RandomizerLength;
        byte[] randomizers = TestData.Bytes("eight randomizers", 8 * randomizerLength);
        KeyAddress address = Addresses[1];
        foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in Settings)
            foreach (int digestLength in new[] { 1, 32, 33, 80 })
                for (int m = 0; m < 6; m++)
                {
                    byte[] message = Message(m), atOnce = new byte[8 * digestLength], each = new byte[8 * digestLength];
                    byte[] expected = Enumerable.Range(0, 8).SelectMany(k =>
                        PrimitivesReference.Digest(setting, address.Tree, address.Index, randomizers[(k * randomizerLength)..((k + 1) * randomizerLength)], message, digestLength)).ToArray();
                    PrimitivesHash.MessageDigestX8(context, address, randomizers, randomizerLength, message, digestLength, atOnce);
                    PrimitivesHash.MessageDigestEach(context, address, randomizers, randomizerLength, message, digestLength, each);
                    string name = $"P={context.PublicParameter.Length}, {message.Length} bytes, digest of {digestLength} bytes";
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(atOnce, Is.EqualTo(expected), $"{name}: at once");
                        Assert.That(each, Is.EqualTo(expected), $"{name}: one after another");
                    }
                }
    }

    /// <summary>
    /// Messages whose hash input does not fit in one array. The target-sum signer hashes a message under eight
    /// randomizers at once from one buffer: signatures for the longest message that this buffer holds and for the next
    /// length. The digest of a message of the largest array size.
    /// </summary>
    [Test, Explicit("Takes long"), Category("LongRunning")]
    public void LongMessages()
    {
        (PrimitivesContext context, PrimitivesReference.Setting setting) = Settings[0];
        TargetSumParameters p = new(12, 2, 6);
        byte[] publicKey = new byte[context.N], signature = new byte[TargetSum.SignatureLength(context, p)];
        TargetSum.GenerateKey(context, p, Seed, publicKey);
        int referenceAttempts = 0;
        PrimitivesReference.OneTime reference = PrimitivesReference.TargetSum(setting, Seed, p.Dimension, p.Base, p.TargetSum, count => referenceAttempts = count);
        int limit = Array.MaxLength / 8 - context.PublicParameter.Length - 16 - TargetSumParameters.RandomizerLength;
        foreach (int length in new[] { limit, limit + 1 })
        {
            byte[] message = new byte[length];
            new Random(length).NextBytes(message);
            TargetSum.Sign(context, p, Seed, message, signature, out int attempts);
            byte[] expected = reference.Sign(message, 0, 0);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(signature, Is.EqualTo(expected), $"target sum, {length} bytes: signature");
                Assert.That(attempts, Is.EqualTo(referenceAttempts), $"target sum, {length} bytes: attempts");
                Assert.That(TargetSum.Verify(context, p, publicKey, message, signature), Is.True, $"target sum, {length} bytes: verify");
            }
        }

        byte[] largest = new byte[Array.MaxLength], randomizer = TestData.Bytes("long randomizer", TargetSumParameters.RandomizerLength), digest = new byte[32];
        new Random(1).NextBytes(largest);
        PrimitivesHash.MessageDigest(context, Addresses[1], randomizer, largest, digest);
        Assert.That(digest, Is.EqualTo(PrimitivesReference.Digest(setting, Addresses[1].Tree, Addresses[1].Index, randomizer, largest, digest.Length)), "digest of the largest message");
    }

    private static void CompareForest(bool fors, ForestParameters p, PrimitivesContext context, PrimitivesReference.Setting setting, int messages, bool changes)
    {
        string name = $"{(fors ? "FORS" : "HORS")} a={p.A} k={p.K} n={context.N} P={context.PublicParameter.Length}";
        int length = fors ? Fors.SignatureLength(context, p) : Hors.SignatureLength(context, p);
        Assert.That(length, Is.EqualTo(p.K * (p.A + 1) * context.N), $"{name}: length");
        Compare(name, context, length,
            a => { byte[] pk = new byte[context.N]; if (fors) Fors.GenerateKey(context, p, Seed, pk, a); else Hors.GenerateKey(context, p, Seed, pk, a); return pk; },
            (m, a) => { byte[] s = new byte[length]; if (fors) Fors.Sign(context, p, Seed, m, s, a); else Hors.Sign(context, p, Seed, m, s, a); return s; },
            (pk, m, s, a) => fors ? Fors.Verify(context, p, pk, m, s, a) : Hors.Verify(context, p, pk, m, s, a),
            a => PrimitivesReference.ForestPublicKey(setting, Seed, fors, p.A, p.K, a.Tree, a.Index),
            (m, a) => PrimitivesReference.ForestSign(setting, Seed, fors, p.A, p.K, m, a.Tree, a.Index),
            (pk, m, s, a) => PrimitivesReference.ForestVerify(setting, fors, p.A, p.K, pk, m, s, a.Tree, a.Index),
            messages, changes);
    }

    [Test]
    public void Merkle()
    {
        (string Name, OneTimeScheme Scheme, Func<PrimitivesReference.Setting, PrimitivesReference.OneTime> Reference)[] kinds =
        [
            ("Lamport", OneTimeScheme.ForLamport(), s => PrimitivesReference.Lamport(s, Seed)),
            ("WOTS w=16", OneTimeScheme.ForWots(16), s => PrimitivesReference.Winternitz(s, Seed, 16, false)),
            ("WOTS+ w=4", OneTimeScheme.ForWotsPlus(4), s => PrimitivesReference.Winternitz(s, Seed, 4, true)),
            ("WOTS+ w=256", OneTimeScheme.ForWotsPlus(256), s => PrimitivesReference.Winternitz(s, Seed, 256, true)),
            ("target sum 58", OneTimeScheme.ForTargetSum(TargetSumParameters.V58), s => PrimitivesReference.TargetSum(s, Seed, 58, 4, 106)),
            ("target sum 12", OneTimeScheme.ForTargetSum(new TargetSumParameters(12, 4, 20)), s => PrimitivesReference.TargetSum(s, Seed, 12, 4, 20)),
        ];
        foreach ((string name, OneTimeScheme scheme, Func<PrimitivesReference.Setting, PrimitivesReference.OneTime>? makeReference) in kinds)
            foreach ((PrimitivesContext context, PrimitivesReference.Setting setting) in new[] { Settings[0], Settings[3] })
            {
                const int height = 3;
                const uint tree = 9;
                PrimitivesReference.Merkle reference = new(setting, makeReference(setting), height, tree);
                using MerkleSignatureKey key = MerkleSignatureKey.Create(context, scheme, height, Seed, tree);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(key.PublicKey, Is.EqualTo(reference.PublicKey), $"{name}: Merkle root");
                    Assert.That(key.Remaining, Is.EqualTo(8L), $"{name}: remaining");
                }
                byte[] publicKey = key.PublicKey;
                int length = MerkleSignature.SignatureLength(context, scheme, height);
                Assert.That(key.SignatureLength, Is.EqualTo(length), $"{name}: length");
                byte[][] signatures = new byte[8][];
                for (int i = 0; i < 8; i++)
                {
                    Assert.That(key.NextIndex, Is.EqualTo((long)i), $"{name}: next index");
                    byte[] message = Message(i % 4), signature = new byte[length];
                    key.Sign(message, signature);
                    signatures[i] = signature;
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(signature, Is.EqualTo(reference.Sign(message, (uint)i)), $"{name}: signature {i}");
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, signature, tree), Is.True, $"{name}: verify {i}");
                        Assert.That(reference.Verify(publicKey, message, signature, scheme.SignatureLength(context)), Is.True, $"{name}: reference verifies {i}");
                    }
                    if (i > 1) continue;
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, Message(i + 5), signature, tree), Is.False, $"{name}: other message");
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, signature, tree + 1), Is.False, $"{name}: other tree");
                    }
                    for (int position = 0; position < length; position += Math.Max(1, length / 60))
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, Flip(signature, position), tree), Is.False, $"{name}: changed byte {position}");
                    for (int position = length - 3 * context.N; position < length; position += 7)
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, Flip(signature, position), tree), Is.False, $"{name}: changed path byte {position}");
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, signature[..^1], tree), Is.False, $"{name}: short");
                        Assert.That(MerkleSignature.Verify(context, scheme, height, Flip(publicKey, 3), message, signature, tree), Is.False, $"{name}: other root");
                    }
                    // The same signature under another index: the index is part of the tweaks and the path.
                    byte[] moved = (byte[])signature.Clone();
                    moved[0] ^= 1;
                    Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, moved, tree), Is.False, $"{name}: other index");
                    moved[3] = 1;
                    Assert.That(MerkleSignature.Verify(context, scheme, height, publicKey, message, moved, tree), Is.False, $"{name}: index out of range");
                }
                Assert.That(key.Remaining, Is.EqualTo(0L), $"{name}: used up");
                Assert.That(() => key.Sign(Message(0), new byte[length]), Throws.InstanceOf<InvalidOperationException>(), $"{name}: no reuse after the last index");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(key.NextIndex, Is.EqualTo(8L), $"{name}: index stays");
                    Assert.That(signatures[0].AsSpan().SequenceEqual(signatures[1]), Is.False, $"{name}: different keys give different signatures");
                }

                // A key restored at index 5 continues with 5, and a parallel build gives the same tree.
                using MerkleSignatureKey restored = MerkleSignatureKey.Create(context, scheme, height, Seed, tree, nextIndex: 5, maxDegreeOfParallelism: 4);
                Assert.That(restored.PublicKey, Is.EqualTo(publicKey), $"{name}: parallel build");
                byte[] again = new byte[length];
                restored.Sign(Message(1), again);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(again.Length, Is.EqualTo(signatures[5].Length));
                    Assert.That(BitConverter.ToUInt32(again), Is.EqualTo(5u), $"{name}: restored index");
                    Assert.That(again, Is.EqualTo(reference.Sign(Message(1), 5)), $"{name}: restored signature");
                    Assert.That(() => restored.Sign(Message(0), new byte[length - 1]), Throws.InstanceOf<ArgumentException>(), $"{name}: buffer length");
                    Assert.That(restored.NextIndex, Is.EqualTo(6L), $"{name}: a refused call does not use a key");
                }
            }

        MerkleSignatureKey disposed = MerkleSignatureKey.Create(PrimitivesContext.Default, OneTimeScheme.ForWotsPlus(16), 2, Seed);
        disposed.Dispose();
        Assert.That(() => disposed.Sign(Message(0), new byte[disposed.SignatureLength]), Throws.InstanceOf<ObjectDisposedException>(), "disposed key");
        Assert.That(() => MerkleSignatureKey.Create(PrimitivesContext.Default, OneTimeScheme.ForLamport(), 21, Seed), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => MerkleSignatureKey.Create(PrimitivesContext.Default, OneTimeScheme.ForLamport(), 2, Seed, nextIndex: 5), Throws.InstanceOf<ArgumentOutOfRangeException>());

        // A taller tree with several one-time keys per batch and a partial last batch.
        using MerkleSignatureKey tall = MerkleSignatureKey.Create(PrimitivesContext.Default, OneTimeScheme.ForWotsPlus(16), 7, Seed, maxDegreeOfParallelism: 3);
        PrimitivesReference.Merkle tallReference = new(new PrimitivesReference.Setting(new byte[32], 32), PrimitivesReference.Winternitz(new(new byte[32], 32), Seed, 16, true), 7, 0);
        Assert.That(tall.PublicKey, Is.EqualTo(tallReference.PublicKey), "height 7 root");
    }

    /// <summary>The number of attempts of the target-sum signer against the probability computed from the parameters.</summary>
    [Test]
    public void Retries()
    {
        foreach ((TargetSumParameters p, int count, double tolerance) in new[]
        {
            (new TargetSumParameters(16, 4, 24), 4000, 0.08), (new TargetSumParameters(12, 2, 6), 4000, 0.06), (TargetSumParameters.V58, 1000, 0.20), (TargetSumParameters.V64, 120, 0.35),
        })
        {
            double probability = TargetSum.TargetProbability(p), expected = 1 / probability, total = 0;
            byte[] signature = new byte[TargetSum.SignatureLength(PrimitivesContext.Default, p)];
            for (int i = 0; i < count; i++)
            {
                TargetSum.Sign(PrimitivesContext.Default, p, Seed, TestData.Bytes($"retry {i}", 16), signature, out int attempts);
                total += attempts;
            }
            double mean = total / count;
            TestContext.Out.WriteLine($"target sum v={p.Dimension} b={p.Base} T={p.TargetSum}: P = {probability:G4}, expected attempts {expected:F1}, measured {mean:F1} over {count} signatures");
            Assert.That(Math.Abs(mean / expected - 1) < tolerance, Is.True, $"mean attempts {mean} against {expected}");
        }

        // The probability itself, against counting all digit vectors.
        TargetSumParameters brute = new(5, 4, 7);
        int hits = 0;
        for (int x = 0; x < 1 << 10; x++)
            if (Enumerable.Range(0, 5).Sum(i => x >> (2 * i) & 3) == 7) hits++;
        Assert.That(Math.Abs(TargetSum.TargetProbability(brute) - hits / 1024.0) < 1e-12, Is.True, "target probability");
    }
}
