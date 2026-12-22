// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Xmss;

/// <summary>WOTS+, L-trees and tree levels of XMSS (RFC 8391 sections 3.1 and 4.1) on sixteen hash lanes.</summary>
internal static class XmssEngine
{
    private const int Width = Sha256.Width;
    private const int Len = XmssLayout.WotsLength;
    private const int Len1 = 64;

    internal const uint TypeOts = 0, TypeLTree = 1, TypeHashTree = 2;

    // ---- chain sources -------------------------------------------------------------------------------------

    /// <summary>The chains of one signature: from the secret start to the digit, longest first.</summary>
    private ref struct SignChains : IXmssChainSource
    {
        internal uint Layer, Ots;
        internal ulong Tree;
        internal ReadOnlySpan<uint> Secrets;
        internal ReadOnlySpan<byte> Digits;
        internal ReadOnlySpan<int> Order;
        internal Span<byte> Signature;
        private int _next;

        public bool Next(out XmssChainJob job)
        {
            if (_next >= Len) { job = default; return false; }
            int chain = Order[_next++];
            job = new XmssChainJob(Layer, Tree, Ots, chain, 0, Digits[chain], Secrets.Slice(chain * 8, 8), chain);
            return true;
        }

        public void Done(int tag, scoped ReadOnlySpan<uint> result) => XmssHasher.ToBytes(result, Signature.Slice(tag * XmssLayout.N, XmssLayout.N));
    }

    /// <summary>The chains of a verification: from the digit to the end, starting at the signature element, longest first.</summary>
    private ref struct VerifyChains : IXmssChainSource
    {
        internal uint Layer, Ots;
        internal ulong Tree;
        internal ReadOnlySpan<uint> Signature;
        internal ReadOnlySpan<byte> Digits;
        internal ReadOnlySpan<int> Order;
        internal Span<uint> Output;
        private int _next;

        public bool Next(out XmssChainJob job)
        {
            if (_next >= Len) { job = default; return false; }
            int chain = Order[_next++];
            job = new XmssChainJob(Layer, Tree, Ots, chain, Digits[chain], XmssLayout.W - 1, Signature.Slice(chain * 8, 8), chain);
            return true;
        }

        public void Done(int tag, scoped ReadOnlySpan<uint> result) => result.CopyTo(Output.Slice(tag * 8, 8));
    }

    // ---- digits ---------------------------------------------------------------------------------------------

    /// <summary>The 67 base-16 digits of an n-byte message and its checksum (RFC 8391 algorithms 1 and 5).</summary>
    internal static void Digits(ReadOnlySpan<byte> message, Span<byte> digits)
    {
        int checksum = 0;
        for (int i = 0; i < Len1; i++)
        {
            int d = (message[i >> 1] >> (i % 2 == 0 ? 4 : 0)) & 15;
            digits[i] = (byte)d;
            checksum += 15 - d;
        }
        digits[Len1] = (byte)((checksum >> 8) & 15);
        digits[Len1 + 1] = (byte)((checksum >> 4) & 15);
        digits[Len1 + 2] = (byte)(checksum & 15);
    }

    // ---- secrets --------------------------------------------------------------------------------------------

    /// <summary>The WOTS+ secret starts of one key: PRF_keygen(SK_SEED, PUB_SEED || ADRS), 67 of them, sixteen at a time, as eight words each.</summary>
    private static void DeriveSecrets(XmssHasher hasher, ref XmssWork work, uint layer, ulong tree, uint ots, Span<uint> secrets)
    {
        Span<uint> chains = stackalloc uint[Width];
        for (int first = 0; first < Len; first += Width)
        {
            XmssRows.Counting(ref chains[0], (uint)first, Len - 1);
            ref uint b = ref work.B2H[0];
            XmssRows.Broadcast(ref XmssRows.At(ref b, 8), layer);
            XmssRows.Broadcast(ref XmssRows.At(ref b, 9), (uint)(tree >> 32));
            XmssRows.Broadcast(ref XmssRows.At(ref b, 10), (uint)tree);
            XmssRows.Broadcast(ref XmssRows.At(ref b, 11), TypeOts);
            XmssRows.Broadcast(ref XmssRows.At(ref b, 12), ots);
            XmssRows.Copy16(ref XmssRows.At(ref b, 13), ref chains[0]);
            work.Secrets(hasher);
            int batch = Math.Min(Width, Len - first);
            for (int lane = 0; lane < batch; lane++)
                for (int w = 0; w < 8; w++) secrets[(first + lane) * 8 + w] = work.S[Width * w + lane];
        }
    }

    // ---- leaves ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The leaves of <paramref name="count"/> (at most sixteen) consecutive keys of a tree, the sixteen lanes being the
    /// keys: for each of the 67 chains the secret start, then 15 steps, all in lockstep with nothing but copies of rows
    /// between the hashes; then the L-tree (RFC 8391 algorithm 8) over the chain ends, level by level. Eight words per leaf.
    /// </summary>
    internal static void ComputeLeaves(XmssHasher hasher, uint layer, ulong tree, uint firstOts, int count, Span<uint> leaves)
    {
        Span<uint> memory = stackalloc uint[XmssWork.Size];
        XmssWork work = new(memory, hasher);
        uint[] endsBuffer = ArrayPool<uint>.Shared.Rent(Len * 128);
        try
        {
            Span<uint> ends = endsBuffer.AsSpan(0, Len * 128);
            Span<uint> ots = stackalloc uint[Width];
            XmssRows.Counting(ref ots[0], firstOts, firstOts + (uint)count - 1);
            work.SetAddress(layer, tree, TypeOts);
            ref uint b = ref work.B2H[0];
            XmssRows.Broadcast(ref XmssRows.At(ref b, 8), layer);
            XmssRows.Broadcast(ref XmssRows.At(ref b, 9), (uint)(tree >> 32));
            XmssRows.Broadcast(ref XmssRows.At(ref b, 10), (uint)tree);
            XmssRows.Broadcast(ref XmssRows.At(ref b, 11), TypeOts);
            XmssRows.Copy16(ref XmssRows.At(ref b, 12), ref ots[0]);
            for (int p = 0; p < 2; p++) XmssRows.Copy16(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref work.P1[0]), 4), ref ots[0]);
            for (int chain = 0; chain < Len; chain++)
            {
                XmssRows.Broadcast(ref XmssRows.At(ref b, 13), (uint)chain);
                work.Secrets(hasher);
                XmssRows.Broadcast(ref XmssRows.At(ref work.P0[0], 5), (uint)chain);
                XmssRows.Broadcast(ref XmssRows.At(ref work.P1[0], 5), (uint)chain);
                for (uint step = 0; step < XmssLayout.W - 1; step++)
                {
                    XmssRows.Broadcast(ref XmssRows.At(ref work.P0[0], 6), step);
                    XmssRows.Broadcast(ref XmssRows.At(ref work.P1[0], 6), step);
                    work.F(hasher);
                }
                work.S.CopyTo(ends.Slice(chain * 128, 128));
            }
            // The L-tree: pairs of nodes become one, the last of an odd level moves up unchanged.
            work.SetAddress(layer, tree, TypeLTree);
            for (int p = 0; p < 3; p++) XmssRows.Copy16(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]), 4), ref ots[0]);
            int l = Len;
            uint height = 0;
            while (l > 1)
            {
                int pairs = l >> 1;
                for (int p = 0; p < 3; p++) XmssRows.Broadcast(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]), 5), height);
                for (uint i = 0; i < pairs; i++)
                {
                    for (int p = 0; p < 3; p++) XmssRows.Broadcast(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]), 6), i);
                    work.H(hasher, ref ends[(int)(2 * i) * 128], ref ends[(int)(2 * i + 1) * 128]);
                    work.S.CopyTo(ends.Slice((int)i * 128, 128));
                }
                if ((l & 1) != 0) ends.Slice((l - 1) * 128, 128).CopyTo(ends.Slice(pairs * 128, 128));
                l = pairs + (l & 1);
                height++;
            }
            for (int lane = 0; lane < count; lane++)
                for (int w = 0; w < 8; w++) leaves[lane * 8 + w] = ends[Width * w + lane];
        }
        finally
        {
            memory.Clear();
            ArrayPool<uint>.Shared.Return(endsBuffer);
        }
    }

    // ---- tree levels ----------------------------------------------------------------------------------------

    /// <summary>
    /// Hashes <paramref name="count"/> pairs of nodes (eight words each, node-major) with H, sixteen pairs at a time. The
    /// parent with number j has index <paramref name="firstIndex"/> + j (row 6 of the address). The caller has set
    /// the other address words of the three PRF blocks of <paramref name="work"/>. <paramref name="parents"/> may be the
    /// start of <paramref name="children"/>: every batch reads its pairs before writing its parents, which lie below them.
    /// </summary>
    private static void HashPairs(XmssHasher hasher, ref XmssWork work, ReadOnlySpan<uint> children, Span<uint> parents, int count, uint firstIndex)
    {
        Span<uint> left = stackalloc uint[128], right = stackalloc uint[128], index = stackalloc uint[Width];
        for (int first = 0; first < count; first += Width)
        {
            int batch = Math.Min(Width, count - first);
            for (int lane = 0; lane < Width; lane++)
            {
                int task = first + Math.Min(lane, batch - 1);
                for (int w = 0; w < 8; w++)
                {
                    left[Width * w + lane] = children[2 * task * 8 + w];
                    right[Width * w + lane] = children[(2 * task + 1) * 8 + w];
                }
            }
            XmssRows.Counting(ref index[0], firstIndex + (uint)first, firstIndex + (uint)(count - 1));
            XmssRows.Copy16(ref XmssRows.At(ref work.P0[0], 6), ref index[0]);
            XmssRows.Copy16(ref XmssRows.At(ref work.P1[0], 6), ref index[0]);
            XmssRows.Copy16(ref XmssRows.At(ref work.P2[0], 6), ref index[0]);
            work.H(hasher, ref left[0], ref right[0]);
            for (int lane = 0; lane < batch; lane++)
                for (int w = 0; w < 8; w++) parents[(first + lane) * 8 + w] = work.S[Width * w + lane];
        }
    }

    /// <summary>
    /// Hashes pairs of nodes of level <paramref name="childLevel"/> into the next level: <paramref name="children"/> has
    /// 2 * count nodes. The parent with number j has index <paramref name="firstParent"/> + j in its level.
    /// </summary>
    internal static void Parents(XmssHasher hasher, uint layer, ulong tree, uint childLevel, uint firstParent, int count, ReadOnlySpan<uint> children, Span<uint> parents)
    {
        Span<uint> memory = stackalloc uint[XmssWork.Size];
        XmssWork work = new(memory, hasher);
        work.SetAddress(layer, tree, TypeHashTree);
        for (int p = 0; p < 3; p++)
        {
            XmssRows.Broadcast(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]), 4), 0);
            XmssRows.Broadcast(ref XmssRows.At(ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]), 5), childLevel);
        }
        HashPairs(hasher, ref work, children, parents, count, firstParent);
    }

    /// <summary>The number of words that <see cref="ComputeSubtree"/> needs: all levels 0 to k, eight words per node.</summary>
    internal static int SubtreeWords(int k) => ((2 << k) - 1) * 8;

    /// <summary>The offset of a level of a subtree of height k, in nodes.</summary>
    internal static int LevelOffset(int k, int level) => (2 << k) - (2 << (k - level));

    /// <summary>Computes all nodes of the subtree of height k that starts at leaf <paramref name="firstLeaf"/>, level 0 first.</summary>
    internal static void ComputeSubtree(XmssHasher hasher, uint layer, ulong tree, uint firstLeaf, int k, Span<uint> nodes)
    {
        int leaves = 1 << k;
        for (int g = 0; g < leaves; g += Width)
        {
            int count = Math.Min(Width, leaves - g);
            ComputeLeaves(hasher, layer, tree, firstLeaf + (uint)g, count, nodes.Slice(g * 8, count * 8));
        }
        for (int level = 0; level < k; level++)
        {
            int count = leaves >> (level + 1);
            Parents(hasher, layer, tree, (uint)level, firstLeaf >> (level + 1), count,
                nodes.Slice(LevelOffset(k, level) * 8, 2 * count * 8), nodes.Slice(LevelOffset(k, level + 1) * 8, count * 8));
        }
    }

    // ---- one-time signatures --------------------------------------------------------------------------------

    /// <summary>The WOTS+ signature of an n-byte message with one-time key <paramref name="ots"/> (RFC 8391 algorithm 5).</summary>
    internal static void WotsSign(XmssHasher hasher, uint layer, ulong tree, uint ots, ReadOnlySpan<byte> message, Span<byte> signature)
    {
        Span<byte> digits = stackalloc byte[Len];
        Digits(message, digits);
        Span<uint> secrets = stackalloc uint[Len * 8];
        Span<uint> memory = stackalloc uint[XmssWork.Size];
        try
        {
            XmssWork work = new(memory, hasher);
            DeriveSecrets(hasher, ref work, layer, tree, ots, secrets);
            memory.Clear();
            // The longest chains first, so that the lanes run dry together.
            Span<int> lengths = stackalloc int[Len], order = stackalloc int[Len];
            for (int i = 0; i < Len; i++) lengths[i] = digits[i];
            XmssRows.OrderDescending(lengths, order);
            SignChains source = new() { Layer = layer, Ots = ots, Tree = tree, Secrets = secrets, Digits = digits, Order = order, Signature = signature };
            XmssChains.Run(hasher, ref source);
        }
        finally
        {
            memory.Clear();
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(secrets));
        }
    }

    // ---- verification ---------------------------------------------------------------------------------------

    /// <summary>The L-tree over the 67 chain ends as a fixed list of H tasks, level by level; node slots 0 to 66 are the ends, task t makes slot 67 + t.</summary>
    private sealed class LTreePlan
    {
        internal readonly int TaskCount;
        internal readonly int[] Left, Right, Level, Index, LevelStart;
        internal readonly int FinalSlot;

        internal LTreePlan()
        {
            List<int> left = [], right = [], level = [], index = [], starts = [];
            List<int> nodes = [.. Enumerable.Range(0, Len)];
            int slot = Len, l = 0;
            while (nodes.Count > 1)
            {
                starts.Add(left.Count);
                List<int> next = [];
                for (int i = 0; i < nodes.Count / 2; i++)
                {
                    left.Add(nodes[2 * i]); right.Add(nodes[2 * i + 1]); level.Add(l); index.Add(i);
                    next.Add(slot++);
                }
                if ((nodes.Count & 1) != 0) next.Add(nodes[^1]);
                nodes = next;
                l++;
            }
            starts.Add(left.Count);
            TaskCount = left.Count;
            Left = [.. left]; Right = [.. right]; Level = [.. level]; Index = [.. index]; LevelStart = [.. starts];
            FinalSlot = nodes[0];
        }
    }

    private static readonly LTreePlan Plan = new();

    /// <summary>
    /// The root of a layer that a WOTS+ signature, its message and an authentication path imply (RFC 8391 algorithms 6, 8
    /// and 13, with the leaf index equal to the one-time key <paramref name="ots"/>): the chains continued to their ends,
    /// the L-tree over the ends, the climb up the tree. Eight words in <paramref name="node"/>.
    /// </summary>
    /// <remarks>
    /// The three PRFs of an H and the first block of its hash do not depend on the nodes, so they are done up front for
    /// all 66 L-tree hashes and all path hashes together, sixteen tasks per batch of lanes with no idle lane but the
    /// last few; the lanes of a batch keep their meaning, so what is left of an H (two compressions) runs on the lanes of
    /// the batch that hold the tasks of one level. The path climbs on one state at a time.
    /// </remarks>
    internal static void RootFromSignature(XmssHasher hasher, uint layer, ulong tree, uint ots, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, int height, ReadOnlySpan<byte> path, Span<uint> node)
    {
        const int MaxHeight = 20;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxHeight);
        LTreePlan plan = Plan;
        Span<byte> digits = stackalloc byte[Len];
        Digits(message, digits);
        Span<uint> sig = stackalloc uint[Len * 8], nodes = stackalloc uint[(Len + plan.TaskCount) * 8];
        for (int i = 0; i < Len; i++) XmssHasher.ToWords(signature.Slice(i * XmssLayout.N, XmssLayout.N), sig.Slice(i * 8, 8));
        Span<int> lengths = stackalloc int[Len], order = stackalloc int[Len];
        for (int i = 0; i < Len; i++) lengths[i] = XmssLayout.W - 1 - digits[i];
        XmssRows.OrderDescending(lengths, order);
        VerifyChains source = new() { Layer = layer, Ots = ots, Tree = tree, Signature = sig, Digits = digits, Order = order, Output = nodes };
        XmssChains.Run(hasher, ref source);

        int total = plan.TaskCount + height, batches = (total + Width - 1) / Width;
        Span<uint> memory = stackalloc uint[XmssWork.Size];
        Span<uint> pre = stackalloc uint[batches * 384];
        XmssWork work = new(memory, hasher);
        work.SetAddress(layer, tree, 0);
        Span<uint> type = stackalloc uint[Width], ots16 = stackalloc uint[Width], level16 = stackalloc uint[Width], index16 = stackalloc uint[Width];
        for (int b = 0; b < batches; b++)
        {
            for (int lane = 0; lane < Width; lane++)
            {
                int t = Math.Min(b * Width + lane, total - 1);
                if (t < plan.TaskCount) { type[lane] = TypeLTree; ots16[lane] = ots; level16[lane] = (uint)plan.Level[t]; index16[lane] = (uint)plan.Index[t]; }
                else
                {
                    int level = t - plan.TaskCount;
                    type[lane] = TypeHashTree; ots16[lane] = 0; level16[lane] = (uint)level; index16[lane] = ots >> (level + 1);
                }
            }
            for (int p = 0; p < 3; p++)
            {
                ref uint block = ref (p == 0 ? ref work.P0[0] : ref p == 1 ? ref work.P1[0] : ref work.P2[0]);
                XmssRows.Copy16(ref XmssRows.At(ref block, 3), ref type[0]);
                XmssRows.Copy16(ref XmssRows.At(ref block, 4), ref ots16[0]);
                XmssRows.Copy16(ref XmssRows.At(ref block, 5), ref level16[0]);
                XmssRows.Copy16(ref XmssRows.At(ref block, 6), ref index16[0]);
            }
            work.HPrepare(hasher);
            work.S.CopyTo(pre.Slice(b * 384, 128));
            work.M0.CopyTo(pre.Slice(b * 384 + 128, 128));
            work.M1.CopyTo(pre.Slice(b * 384 + 256, 128));
        }

        // The L-tree: the tasks of a level, in the lanes that their batch gave them.
        Span<uint> left = stackalloc uint[128], right = stackalloc uint[128];
        for (int level = 0; level + 1 < plan.LevelStart.Length; level++)
        {
            int first = plan.LevelStart[level], end = plan.LevelStart[level + 1];
            while (first < end)
            {
                int b = first / Width, last = Math.Min(end, (b + 1) * Width);
                for (int t = first; t < last; t++)
                {
                    int lane = t - b * Width;
                    for (int w = 0; w < 8; w++)
                    {
                        left[Width * w + lane] = nodes[plan.Left[t] * 8 + w];
                        right[Width * w + lane] = nodes[plan.Right[t] * 8 + w];
                    }
                }
                pre.Slice(b * 384, 128).CopyTo(work.S);
                pre.Slice(b * 384 + 128, 128).CopyTo(work.M0);
                pre.Slice(b * 384 + 256, 128).CopyTo(work.M1);
                work.HFinish(ref left[0], ref right[0]);
                for (int t = first; t < last; t++)
                {
                    int lane = t - b * Width;
                    for (int w = 0; w < 8; w++) nodes[(Len + t) * 8 + w] = work.S[Width * w + lane];
                }
                first = last;
            }
        }
        nodes.Slice(plan.FinalSlot * 8, 8).CopyTo(node);

        // The path: the second and third block of H as the byte-wise engine reads them: L xor BM0, R xor BM1, then the padding.
        Span<uint> block2 = stackalloc uint[32], state = stackalloc uint[8], sibling = stackalloc uint[8];
        block2.Clear();
        block2[16] = XmssHasher.Be(0x80000000u);
        block2[31] = XmssHasher.Be(128 * 8);
        for (int level = 0; level < height; level++)
        {
            XmssHasher.ToWords(path.Slice(level * XmssLayout.N, XmssLayout.N), sibling);
            int t = plan.TaskCount + level, b = t / Width, lane = t % Width;
            bool leftChild = ((ots >> level) & 1) == 0;
            for (int w = 0; w < 8; w++)
            {
                state[w] = pre[b * 384 + Width * w + lane];
                uint m0 = pre[b * 384 + 128 + Width * w + lane], m1 = pre[b * 384 + 256 + Width * w + lane];
                block2[w] = XmssHasher.Be((leftChild ? node[w] : sibling[w]) ^ m0);
                block2[8 + w] = XmssHasher.Be((leftChild ? sibling[w] : node[w]) ^ m1);
            }
            Sha256.Compress(ref state[0], ref Unsafe.As<uint, byte>(ref block2[0]), 2);
            state.CopyTo(node);
        }
        memory.Clear();
    }
}
