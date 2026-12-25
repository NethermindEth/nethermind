// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.PQ.Test;

/// <summary>
/// A second implementation of the schemes in Nethermind.PQ.Primitives, written from the definitions in the
/// documentation of that module and deliberately simple: one hash at a time with BouncyCastle's Keccak-256, byte arrays and
/// lists everywhere, no batching, no sharing of code with the library (the numbers of the tweak kinds are repeated here as literals).
/// It is the baseline of the benchmarks and the second opinion of the tests.
///
/// Th(P, T, M) = first n bytes of Keccak-256(P || T || M); PRF(seed, T) = first n bytes of Keccak-256(seed || T);
/// T = kind (1 byte), aux (1), chain (2), tree (4), key (4), position (4), numbers little-endian: 16 bytes.
/// </summary>
internal static class PrimitivesReference
{
    internal sealed record Setting(byte[] P, int N);

    internal sealed record OneTime(Func<uint, uint, byte[]> PublicKey, Func<byte[], uint, uint, byte[]> Sign, Func<byte[], byte[], uint, uint, byte[]?> Recover)
    {
        internal bool Verify(byte[] publicKey, byte[] message, byte[] signature, uint tree, uint key) =>
            Recover(message, signature, tree, key) is { } recovered && recovered.AsSpan().SequenceEqual(publicKey);
    }

    // ----- the basic functions -----

    private static byte[] Keccak(params byte[][] parts)
    {
        KeccakDigest digest = new(256);
        foreach (byte[] part in parts) digest.BlockUpdate(part, 0, part.Length);
        byte[] output = new byte[32];
        digest.DoFinal(output, 0);
        return output;
    }

    internal static byte[] T(int kind, int aux, int chain, uint tree, uint key, uint position)
    {
        byte[] t = new byte[16];
        t[0] = (byte)kind;
        t[1] = (byte)aux;
        BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(2), (ushort)chain);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(4), tree);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(8), key);
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(12), position);
        return t;
    }

    internal static byte[] Th(Setting s, byte[] t, params byte[][] message) => Keccak([s.P, t, .. message])[..s.N];

    internal static byte[] Prf(Setting s, byte[] seed, byte[] t) => Keccak(seed, t)[..s.N];

    internal static byte[] Digest(Setting s, uint tree, uint key, byte[] randomizer, byte[] message, int length)
    {
        List<byte> digest = [];
        for (uint block = 0; digest.Count < length; block++)
            digest.AddRange(Keccak(s.P, T(0x51, 0, 0, tree, key, block), randomizer, message));
        return digest.Take(length).ToArray();
    }

    private static int Bits(byte[] bytes, int start, int width)
    {
        int value = 0;
        for (int i = 0; i < width; i++)
        {
            int bit = start + i;
            value = 2 * value + ((bytes[bit / 8] >> (7 - bit % 8)) & 1);
        }
        return value;
    }

    internal static byte[] Tree(Setting s, int kind, int chain, uint tree, uint key, List<byte[]> level)
    {
        for (int height = 1; level.Count > 1; height++)
        {
            List<byte[]> parents = [];
            for (int m = 0; m + 1 < level.Count; m += 2)
                parents.Add(Th(s, T(kind, height, chain, tree, key, (uint)(m / 2)), level[m], level[m + 1]));
            if (level.Count % 2 == 1) parents.Add(level[^1]);
            level = parents;
        }
        return level[0];
    }

    private static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    // ----- Lamport -----

    internal static OneTime Lamport(Setting s, byte[] seed)
    {
        byte[] Sk(uint tree, uint key, int i, int b) => Prf(s, seed, T(0x01, 0, i, tree, key, (uint)b));
        byte[] Pub(uint tree, uint key, int i, int b, byte[] sk) => Th(s, T(0x11, 0, i, tree, key, (uint)b), sk);
        byte[] PublicKey(uint tree, uint key)
        {
            List<byte[]> leaves = [];
            for (int i = 0; i < 256; i++)
                for (int b = 0; b < 2; b++) leaves.Add(Pub(tree, key, i, b, Sk(tree, key, i, b)));
            return Tree(s, 0x12, 0, tree, key, leaves);
        }
        byte[] Sign(byte[] message, uint tree, uint key)
        {
            byte[] digest = Digest(s, tree, key, [], message, 32);
            List<byte> signature = [];
            for (int i = 0; i < 256; i++)
            {
                int b = Bits(digest, i, 1);
                signature.AddRange(Sk(tree, key, i, b));
                signature.AddRange(Pub(tree, key, i, 1 - b, Sk(tree, key, i, 1 - b)));
            }
            return [.. signature];
        }
        byte[]? Recover(byte[] message, byte[] signature, uint tree, uint key)
        {
            if (signature.Length != 512 * s.N) return null;
            byte[] digest = Digest(s, tree, key, [], message, 32);
            List<byte[]> leaves = [];
            for (int i = 0; i < 256; i++)
            {
                int b = Bits(digest, i, 1);
                byte[] revealed = Pub(tree, key, i, b, signature[(2 * i * s.N)..((2 * i + 1) * s.N)]);
                byte[] other = signature[((2 * i + 1) * s.N)..((2 * i + 2) * s.N)];
                leaves.Add(b == 0 ? revealed : other);
                leaves.Add(b == 0 ? other : revealed);
            }
            return Tree(s, 0x12, 0, tree, key, leaves);
        }
        return new OneTime(PublicKey, Sign, Recover);
    }

    // ----- Winternitz -----

    internal static int[] WotsDigits(int w, byte[] digest)
    {
        int bits = (int)Math.Log2(w), len1 = 256 / bits;
        List<int> digits = [];
        for (int i = 0; i < len1; i++) digits.Add(Bits(digest, i * bits, bits));
        int checksum = digits.Sum(d => w - 1 - d), len2 = 1;
        while (Math.Pow(w, len2) <= len1 * (w - 1)) len2++;
        List<int> tail = [];
        for (int j = 0; j < len2; j++, checksum /= w) tail.Insert(0, checksum % w);
        digits.AddRange(tail);
        return [.. digits];
    }

    /// <summary>The value of a chain after steps start..start+count-1, with the tweak of WOTS (plain) or WOTS+ (per step).</summary>
    internal static byte[] Walk(Setting s, bool plus, uint tree, uint key, int chain, byte[] x, int start, int count)
    {
        for (int j = start; j < start + count; j++)
            x = plus ? Th(s, T(0x23, 0, chain, tree, key, (uint)j), x) : Th(s, T(0x21, 0, 0, tree, key, 0), x);
        return x;
    }

    internal static OneTime Winternitz(Setting s, byte[] seed, int w, bool plus)
    {
        byte[] Sk(uint tree, uint key, int i) => Prf(s, seed, T(0x02, 0, i, tree, key, 0));
        byte[] Root(uint tree, uint key, List<byte[]> ends) => Tree(s, plus ? 0x24 : 0x22, 0, tree, key, ends);
        byte[] PublicKey(uint tree, uint key)
        {
            List<byte[]> ends = [];
            int count = WotsDigits(w, new byte[32]).Length;
            for (int i = 0; i < count; i++) ends.Add(Walk(s, plus, tree, key, i, Sk(tree, key, i), 0, w - 1));
            return Root(tree, key, ends);
        }
        byte[] Sign(byte[] message, uint tree, uint key)
        {
            int[] digits = WotsDigits(w, Digest(s, tree, key, [], message, 32));
            List<byte> signature = [];
            for (int i = 0; i < digits.Length; i++) signature.AddRange(Walk(s, plus, tree, key, i, Sk(tree, key, i), 0, digits[i]));
            return [.. signature];
        }
        byte[]? Recover(byte[] message, byte[] signature, uint tree, uint key)
        {
            int[] digits = WotsDigits(w, Digest(s, tree, key, [], message, 32));
            if (signature.Length != digits.Length * s.N) return null;
            List<byte[]> ends = [];
            for (int i = 0; i < digits.Length; i++)
                ends.Add(Walk(s, plus, tree, key, i, signature[(i * s.N)..((i + 1) * s.N)], digits[i], w - 1 - digits[i]));
            return Root(tree, key, ends);
        }
        return new OneTime(PublicKey, Sign, Recover);
    }

    // ----- target sum -----

    internal static int[] TargetSumDigits(int v, int b, byte[] digest)
    {
        int bits = (int)Math.Log2(b);
        return Enumerable.Range(0, v).Select(i => Bits(digest, i * bits, bits)).ToArray();
    }

    internal static byte[] TargetSumWalk(Setting s, uint tree, uint key, int chain, byte[] x, int start, int count)
    {
        for (int j = start; j < start + count; j++) x = Th(s, T(0x25, 0, chain, tree, key, (uint)j), x);
        return x;
    }

    internal static OneTime TargetSum(Setting s, byte[] seed, int v, int b, int target, Action<int>? attempts = null)
    {
        int bits = (int)Math.Log2(b), digestLength = (v * bits + 7) / 8;
        byte[] Sk(uint tree, uint key, int i) => Prf(s, seed, T(0x03, 0, i, tree, key, 0));
        byte[] PublicKey(uint tree, uint key)
        {
            List<byte[]> ends = [];
            for (int i = 0; i < v; i++) ends.Add(TargetSumWalk(s, tree, key, i, Sk(tree, key, i), 0, b - 1));
            return Tree(s, 0x26, 0, tree, key, ends);
        }
        byte[] Sign(byte[] message, uint tree, uint key)
        {
            byte[] baseBytes = Keccak(seed, T(0x04, 0, 0, tree, key, 0), message)[..8];
            for (ulong counter = 0; ; counter++)
            {
                byte[] randomizer = new byte[16];
                baseBytes.CopyTo(randomizer, 0);
                BinaryPrimitives.WriteUInt64LittleEndian(randomizer.AsSpan(8), counter);
                int[] digits = TargetSumDigits(v, b, Digest(s, tree, key, randomizer, message, digestLength));
                if (digits.Sum() != target) continue;
                attempts?.Invoke((int)counter + 1);
                List<byte> signature = [.. randomizer];
                for (int i = 0; i < v; i++) signature.AddRange(TargetSumWalk(s, tree, key, i, Sk(tree, key, i), 0, digits[i]));
                return [.. signature];
            }
        }
        byte[]? Recover(byte[] message, byte[] signature, uint tree, uint key)
        {
            if (signature.Length != 16 + v * s.N) return null;
            int[] digits = TargetSumDigits(v, b, Digest(s, tree, key, signature[..16], message, digestLength));
            if (digits.Sum() != target) return null;
            List<byte[]> ends = [];
            for (int i = 0; i < v; i++)
                ends.Add(TargetSumWalk(s, tree, key, i, signature[(16 + i * s.N)..(16 + (i + 1) * s.N)], digits[i], b - 1 - digits[i]));
            return Tree(s, 0x26, 0, tree, key, ends);
        }
        return new OneTime(PublicKey, Sign, Recover);
    }

    // ----- HORS and FORS -----

    /// <summary>A tree over 2^a leaves: levels[0] are the leaves, levels[a] the root.</summary>
    private static List<byte[][]> BuildTree(Setting s, byte[] seed, bool fors, int a, int number, uint tree, uint key)
    {
        List<byte[][]> levels = [];
        byte[][] leaves = new byte[1 << a][];
        for (int j = 0; j < leaves.Length; j++)
        {
            byte[] sk = Prf(s, seed, T(fors ? 0x05 : 0x06, 0, number, tree, key, (uint)j));
            leaves[j] = Th(s, T(fors ? 0x33 : 0x31, 0, number, tree, key, (uint)j), sk);
        }
        levels.Add(leaves);
        for (int h = 1; h <= a; h++)
        {
            byte[][] below = levels[h - 1], above = new byte[below.Length / 2][];
            for (int m = 0; m < above.Length; m++)
                above[m] = Th(s, T(fors ? 0x34 : 0x32, h, number, tree, key, (uint)m), below[2 * m], below[2 * m + 1]);
            levels.Add(above);
        }
        return levels;
    }

    internal static int[] ForestIndices(int a, int k, byte[] digest) => Enumerable.Range(0, k).Select(i => Bits(digest, i * a, a)).ToArray();

    internal static byte[] ForestPublicKey(Setting s, byte[] seed, bool fors, int a, int k, uint tree, uint key)
    {
        if (!fors) return BuildTree(s, seed, false, a, 0, tree, key)[a][0];
        List<byte[]> roots = [];
        for (int i = 0; i < k; i++) roots.Add(BuildTree(s, seed, true, a, i, tree, key)[a][0]);
        return Th(s, T(0x35, 0, 0, tree, key, 0), [.. roots]);
    }

    internal static byte[] ForestSign(Setting s, byte[] seed, bool fors, int a, int k, byte[] message, uint tree, uint key)
    {
        int[] indices = ForestIndices(a, k, Digest(s, tree, key, [], message, (k * a + 7) / 8));
        List<byte> signature = [];
        Dictionary<int, List<byte[][]>> trees = [];
        for (int e = 0; e < k; e++)
        {
            int number = fors ? e : 0;
            if (!trees.TryGetValue(number, out List<byte[][]>? levels)) trees[number] = levels = BuildTree(s, seed, fors, a, number, tree, key);
            signature.AddRange(Prf(s, seed, T(fors ? 0x05 : 0x06, 0, number, tree, key, (uint)indices[e])));
            for (int h = 0; h < a; h++) signature.AddRange(levels[h][(indices[e] >> h) ^ 1]);
        }
        return [.. signature];
    }

    internal static bool ForestVerify(Setting s, bool fors, int a, int k, byte[] publicKey, byte[] message, byte[] signature, uint tree, uint key)
    {
        int n = s.N, element = (a + 1) * n;
        if (signature.Length != k * element) return false;
        int[] indices = ForestIndices(a, k, Digest(s, tree, key, [], message, (k * a + 7) / 8));
        List<byte[]> roots = [];
        for (int e = 0; e < k; e++)
        {
            int number = fors ? e : 0;
            byte[] node = Th(s, T(fors ? 0x33 : 0x31, 0, number, tree, key, (uint)indices[e]), signature[(e * element)..(e * element + n)]);
            for (int h = 1; h <= a; h++)
            {
                byte[] sibling = signature[(e * element + h * n)..(e * element + (h + 1) * n)];
                bool right = ((indices[e] >> (h - 1)) & 1) == 1;
                node = Th(s, T(fors ? 0x34 : 0x32, h, number, tree, key, (uint)(indices[e] >> h)), right ? sibling : node, right ? node : sibling);
            }
            roots.Add(node);
        }
        if (!fors) return roots.All(r => Same(r, publicKey));
        return Same(Th(s, T(0x35, 0, 0, tree, key, 0), [.. roots]), publicKey);
    }

    // ----- Merkle signature scheme -----

    internal sealed class Merkle
    {
        private readonly Setting _s;
        private readonly OneTime _ots;
        private readonly uint _tree;
        private readonly List<byte[][]> _levels = [];
        internal int Height { get; }

        internal Merkle(Setting s, OneTime ots, int height, uint tree)
        {
            _s = s;
            _ots = ots;
            _tree = tree;
            Height = height;
            byte[][] leaves = new byte[1 << height][];
            for (uint i = 0; i < leaves.Length; i++) leaves[i] = ots.PublicKey(tree, i);
            _levels.Add(leaves);
            for (int h = 1; h <= height; h++)
            {
                byte[][] below = _levels[h - 1], above = new byte[below.Length / 2][];
                for (int m = 0; m < above.Length; m++) above[m] = Th(s, T(0x41, h, 0, tree, 0, (uint)m), below[2 * m], below[2 * m + 1]);
                _levels.Add(above);
            }
        }

        internal byte[] PublicKey => _levels[Height][0];

        internal byte[] Sign(byte[] message, uint index)
        {
            List<byte> signature = [];
            byte[] number = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(number, index);
            signature.AddRange(number);
            signature.AddRange(_ots.Sign(message, _tree, index));
            for (int h = 0; h < Height; h++) signature.AddRange(_levels[h][(index >> h) ^ 1]);
            return [.. signature];
        }

        internal bool Verify(byte[] publicKey, byte[] message, byte[] signature, int otsLength)
        {
            if (signature.Length != 4 + otsLength + Height * _s.N) return false;
            uint index = BinaryPrimitives.ReadUInt32LittleEndian(signature);
            if (index >= 1u << Height) return false;
            byte[]? node = _ots.Recover(message, signature[4..(4 + otsLength)], _tree, index);
            if (node is null) return false;
            for (int h = 1; h <= Height; h++)
            {
                byte[] sibling = signature[(4 + otsLength + (h - 1) * _s.N)..(4 + otsLength + h * _s.N)];
                bool right = ((index >> (h - 1)) & 1) == 1;
                node = Th(_s, T(0x41, h, 0, _tree, 0, index >> h), right ? sibling : node, right ? node : sibling);
            }
            return Same(node, publicKey);
        }
    }
}
