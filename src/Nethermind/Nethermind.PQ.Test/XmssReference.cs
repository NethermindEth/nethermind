// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Test;

/// <summary>
/// A deliberately simple second implementation of XMSS and XMSS^MT (SHA-256, n = 32, w = 16), written from the
/// pseudocode of RFC 8391 and the C of the XMSS reference implementation (xmss-reference, hash.c, wots.c,
/// xmss_commons.c, xmss_core.c): one hash at a time on System.Security.Cryptography.SHA256, no batching, no caching,
/// no shared code with the library. It is slow (a tree of height 10 takes seconds) and is only used to check the
/// library byte for byte.
/// </summary>
internal sealed class XmssReference
{
    private const int N = 32, Len1 = 64, Len2 = 3, Len = 67, W = 16;
    private readonly int _h, _d, _hl;
    private readonly byte[] _skSeed, _skPrf, _pubSeed;

    internal XmssReference(int height, int layers, byte[] skSeed, byte[] skPrf, byte[] pubSeed)
    {
        _h = height; _d = layers; _hl = height / layers;
        _skSeed = skSeed; _skPrf = skPrf; _pubSeed = pubSeed;
    }

    private static byte[] Sha(params byte[][] parts)
    {
        byte[] all = parts.SelectMany(p => p).ToArray();
        return SHA256.HashData(all);
    }

    private static byte[] ToByte(ulong value, int length)
    {
        byte[] b = new byte[length];
        for (int i = 0; i < 8 && i < length; i++) b[length - 1 - i] = (byte)(value >> (8 * i));
        return b;
    }

    private static byte[] AddrBytes(uint[] a)
    {
        byte[] b = new byte[32];
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4 * i), a[i]);
        return b;
    }

    // Address words: 0 layer, 1-2 tree, 3 type, 4 ots / ltree / padding, 5 chain / height, 6 hash / index, 7 key and mask.
    private static uint[] Addr(uint layer, ulong tree, uint type) => [layer, (uint)(tree >> 32), (uint)tree, type, 0, 0, 0, 0];

    private static byte[] Prf(byte[] key, byte[] input32) => Sha(ToByte(3, 32), key, input32);
    private byte[] PrfKeygen(byte[] key, byte[] input64) => Sha(ToByte(4, 32), key, input64);

    private byte[] F(byte[] input, uint[] addr)
    {
        addr[7] = 0;
        byte[] key = Prf(_pubSeed, AddrBytes(addr));
        addr[7] = 1;
        byte[] mask = Prf(_pubSeed, AddrBytes(addr));
        byte[] masked = new byte[N];
        for (int i = 0; i < N; i++) masked[i] = (byte)(input[i] ^ mask[i]);
        return Sha(ToByte(0, 32), key, masked);
    }

    private byte[] H(byte[] left, byte[] right, uint[] addr)
    {
        addr[7] = 0;
        byte[] key = Prf(_pubSeed, AddrBytes(addr));
        addr[7] = 1;
        byte[] mask0 = Prf(_pubSeed, AddrBytes(addr));
        addr[7] = 2;
        byte[] mask1 = Prf(_pubSeed, AddrBytes(addr));
        byte[] masked = new byte[2 * N];
        for (int i = 0; i < N; i++) { masked[i] = (byte)(left[i] ^ mask0[i]); masked[N + i] = (byte)(right[i] ^ mask1[i]); }
        return Sha(ToByte(1, 32), key, masked);
    }

    private static int[] BaseW(byte[] input, int outLength)
    {
        int[] output = new int[outLength];
        int inIndex = 0, bits = 0;
        byte total = 0;
        for (int i = 0; i < outLength; i++)
        {
            if (bits == 0) { total = input[inIndex++]; bits += 8; }
            bits -= 4;
            output[i] = (total >> bits) & (W - 1);
        }
        return output;
    }

    private static int[] ChainLengths(byte[] message)
    {
        int[] msg = BaseW(message, Len1);
        int csum = 0;
        for (int i = 0; i < Len1; i++) csum += W - 1 - msg[i];
        csum <<= 4;                                   // 8 - ((len2 * 4) % 8)
        byte[] csumBytes = [(byte)(csum >> 8), (byte)csum];
        int[] checksum = BaseW(csumBytes, Len2);
        return [.. msg, .. checksum];
    }

    private byte[][] ExpandSeed(uint[] otsAddr)
    {
        byte[][] sk = new byte[Len][];
        uint[] a = (uint[])otsAddr.Clone();
        a[6] = 0; a[7] = 0;
        for (uint i = 0; i < Len; i++)
        {
            a[5] = i;
            sk[i] = PrfKeygen(_skSeed, [.. _pubSeed, .. AddrBytes(a)]);
        }
        return sk;
    }

    private byte[] GenChain(byte[] input, int start, int steps, uint[] addr)
    {
        byte[] output = (byte[])input.Clone();
        for (int i = start; i < start + steps && i < W; i++)
        {
            addr[6] = (uint)i;
            output = F(output, addr);
        }
        return output;
    }

    private byte[][] WotsPublicKey(uint[] otsAddr)
    {
        byte[][] sk = ExpandSeed(otsAddr);
        uint[] a = (uint[])otsAddr.Clone();
        for (uint i = 0; i < Len; i++) { a[5] = i; sk[i] = GenChain(sk[i], 0, W - 1, a); }
        return sk;
    }

    private byte[][] WotsSign(byte[] message, uint[] otsAddr)
    {
        int[] lengths = ChainLengths(message);
        byte[][] sig = ExpandSeed(otsAddr);
        uint[] a = (uint[])otsAddr.Clone();
        for (uint i = 0; i < Len; i++) { a[5] = i; sig[i] = GenChain(sig[i], 0, lengths[i], a); }
        return sig;
    }

    private byte[][] WotsPublicKeyFromSignature(byte[][] sig, byte[] message, uint[] otsAddr)
    {
        int[] lengths = ChainLengths(message);
        byte[][] pk = new byte[Len][];
        uint[] a = (uint[])otsAddr.Clone();
        for (uint i = 0; i < Len; i++) { a[5] = i; pk[i] = GenChain(sig[i], lengths[i], W - 1 - lengths[i], a); }
        return pk;
    }

    private byte[] LTree(byte[][] pk, uint[] ltreeAddr)
    {
        List<byte[]> nodes = [.. pk];
        uint height = 0;
        uint[] a = (uint[])ltreeAddr.Clone();
        while (nodes.Count > 1)
        {
            a[5] = height;
            List<byte[]> next = [];
            for (int i = 0; i + 1 < nodes.Count; i += 2)
            {
                a[6] = (uint)(i / 2);
                next.Add(H(nodes[i], nodes[i + 1], a));
            }
            if (nodes.Count % 2 == 1) next.Add(nodes[^1]);
            nodes = next;
            height++;
        }
        return nodes[0];
    }

    private byte[] Leaf(uint layer, ulong tree, uint index)
    {
        uint[] ots = Addr(layer, tree, 0);
        ots[4] = index;
        uint[] ltree = Addr(layer, tree, 1);
        ltree[4] = index;
        return LTree(WotsPublicKey(ots), ltree);
    }

    /// <summary>The root and the authentication path of one leaf of the tree, computed level by level from all leaves.</summary>
    private (byte[] Root, byte[][] Path) Tree(uint layer, ulong tree, uint leafIndex)
    {
        List<byte[]> level = [];
        for (uint i = 0; i < 1u << _hl; i++) level.Add(Leaf(layer, tree, i));
        byte[][] path = new byte[_hl][];
        uint index = leafIndex;
        for (int height = 0; height < _hl; height++)
        {
            path[height] = level[(int)(index ^ 1)];
            List<byte[]> next = [];
            for (int i = 0; i < level.Count; i += 2)
            {
                uint[] a = Addr(layer, tree, 2);
                a[5] = (uint)height; a[6] = (uint)(i / 2);
                next.Add(H(level[i], level[i + 1], a));
            }
            level = next;
            index >>= 1;
        }
        return (level[0], path);
    }

    internal byte[] Root() => Tree((uint)(_d - 1), 0, 0).Root;

    internal byte[] PublicKeyBytes(uint oid) => [.. ToByte(oid, 4), .. Root(), .. _pubSeed];

    /// <summary>RFC 8391 algorithms 16 / 11: the signature with index idx (XMSS^MT with d = 1 is XMSS).</summary>
    internal byte[] Sign(ulong idx, byte[] message, byte[]? root = null)
    {
        root ??= Root();
        int idxBytes = _d == 1 ? 4 : (_h + 7) / 8;
        byte[] signature = [];
        byte[] indexField = ToByte(idx, idxBytes);
        byte[] r = Prf(_skPrf, ToByte(idx, 32));
        byte[] mhash = Sha(ToByte(2, 32), r, root, ToByte(idx, 32), message);
        List<byte> output = [.. indexField, .. r];
        ulong rest = idx;
        byte[] current = mhash;
        for (uint layer = 0; layer < _d; layer++)
        {
            uint leaf = (uint)(rest & ((1UL << _hl) - 1));
            rest >>= _hl;
            uint[] ots = Addr(layer, rest, 0);
            ots[4] = leaf;
            foreach (byte[] element in WotsSign(current, ots)) output.AddRange(element);
            (byte[] subRoot, byte[][] path) = Tree(layer, rest, leaf);
            foreach (byte[] node in path) output.AddRange(node);
            current = subRoot;
        }
        return output.ToArray();
    }

    /// <summary>RFC 8391 algorithms 14 / 17.</summary>
    internal static bool Verify(int height, int layers, byte[] root, byte[] pubSeed, byte[] message, byte[] signature)
    {
        XmssReference v = new(height, layers, new byte[N], new byte[N], pubSeed);
        int hl = height / layers, idxBytes = layers == 1 ? 4 : (height + 7) / 8;
        ulong idx = 0;
        for (int i = 0; i < idxBytes; i++) idx = idx << 8 | signature[i];
        byte[] r = signature[idxBytes..(idxBytes + N)];
        byte[] current = Sha(ToByte(2, 32), r, root, ToByte(idx, 32), message);
        int offset = idxBytes + N;
        ulong rest = idx;
        for (uint layer = 0; layer < layers; layer++)
        {
            uint leaf = (uint)(rest & ((1UL << hl) - 1));
            rest >>= hl;
            byte[][] sig = Enumerable.Range(0, Len).Select(i => signature[(offset + i * N)..(offset + (i + 1) * N)]).ToArray();
            offset += Len * N;
            uint[] ots = Addr(layer, rest, 0);
            ots[4] = leaf;
            uint[] ltree = Addr(layer, rest, 1);
            ltree[4] = leaf;
            byte[] node = v.LTree(v.WotsPublicKeyFromSignature(sig, current, ots), ltree);
            uint index = leaf;
            for (int height2 = 0; height2 < hl; height2++)
            {
                byte[] sibling = signature[(offset + height2 * N)..(offset + (height2 + 1) * N)];
                uint[] a = Addr(layer, rest, 2);
                a[5] = (uint)height2; a[6] = index >> 1;
                node = (index & 1) == 0 ? v.H(node, sibling, a) : v.H(sibling, node, a);
                index >>= 1;
            }
            offset += hl * N;
            current = node;
        }
        return current.SequenceEqual(root);
    }
}
