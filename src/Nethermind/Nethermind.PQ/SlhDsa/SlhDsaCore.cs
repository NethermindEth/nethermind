// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nethermind.PQ.SlhDsa;

/// <summary>
/// How a key generation or a signature is cut into work items, and where everything lives in the scratch buffer.
/// </summary>
/// <remarks>
/// An item is a chunk of leaves of one XMSS tree (WOTS+ public keys, compressed by T_l, then reduced to the root
/// of the chunk), or a chunk of FORS leaves (whole trees or a subtree, reduced likewise). Items do not depend on
/// one another, so they can run on several threads; what is left afterwards (the upper levels above the chunk
/// roots, the FORS public key and the WOTS+ signatures) is small. The plan for one thread and for many differs
/// only in the chunk sizes, and the result does not depend on them.
/// </remarks>
internal readonly struct SlhDsaPlan
{
    internal readonly SlhDsaParameters P;
    internal readonly bool KeyGeneration;
    internal readonly int Layers, FirstLayer;
    internal readonly int XmssChunkBits, XmssChunks, ForsChunkBits, ForsTreesPerChunk, ForsChunks, ForsUpper;
    internal readonly int Group, PkStride, WorkerBytes;
    internal readonly int IndexOffset, CaptureOffset, CaptureLayerBytes, XmssUpperOffset, ForsUpperOffset, ForsTlOffset, SharedBytes;

    internal int Items => ForsChunks + Layers * XmssChunks;

    internal SlhDsaPlan(SlhDsaParameters p, bool keyGeneration, int threads)
    {
        P = p;
        KeyGeneration = keyGeneration;
        int n = p.N, hp = p.HPrime, a = p.A, k = p.K;
        int width = p.HashFamily == SlhDsaHashFamily.Shake ? 8 : 16;
        Group = Math.Max(width, SlhDsaHash.TlWidth(p));
        PkStride = SlhDsaHash.TlPrefix(p) + p.Len * n;
        Layers = keyGeneration ? 1 : p.D;
        FirstLayer = keyGeneration ? p.D - 1 : 0;

        int xmssBits = hp <= 10 ? hp : Math.Max(10, hp - 12);
        int minBits = Math.Min(hp, BitOperations.Log2((uint)Group));
        if (threads > 1)
            while (xmssBits > minBits && Layers << (hp - xmssBits) < 3 * threads) xmssBits--;
        XmssChunkBits = xmssBits;
        XmssChunks = 1 << (hp - xmssBits);

        int forsCapBits = threads > 1 ? 9 : 12;
        if (keyGeneration)
        {
            ForsChunkBits = ForsTreesPerChunk = ForsChunks = ForsUpper = 0;
        }
        else if (a <= forsCapBits)
        {
            ForsChunkBits = a;
            ForsTreesPerChunk = Math.Max(1, (1 << forsCapBits) >> a);
            ForsChunks = (k + ForsTreesPerChunk - 1) / ForsTreesPerChunk;
            ForsUpper = k;
        }
        else
        {
            ForsChunkBits = Math.Max(forsCapBits, a - 12);
            ForsTreesPerChunk = 1;
            ForsChunks = k << (a - ForsChunkBits);
            ForsUpper = ForsChunks;
        }
        int forsChunkLeaves = keyGeneration ? 0 : ForsTreesPerChunk << ForsChunkBits;
        WorkerBytes = Math.Max(((1 << xmssBits) * n) + (Group * PkStride), forsChunkLeaves * n);

        int offset = 0;
        IndexOffset = offset;
        offset += Align(12 * p.D + 4 * k);
        CaptureOffset = offset;
        CaptureLayerBytes = keyGeneration ? 0 : p.Len * p.W * n;
        offset += Align(Layers * CaptureLayerBytes);
        XmssUpperOffset = offset;
        offset += Align(Layers * XmssChunks * n);
        ForsUpperOffset = offset;
        offset += Align(ForsUpper * n);
        ForsTlOffset = offset;
        offset += Align(keyGeneration ? 0 : SlhDsaHash.TlPrefix(p) + k * n);
        SharedBytes = offset;
    }

    private static int Align(int bytes) => (bytes + 63) & ~63;

    internal Span<ulong> Trees(Span<byte> shared) => MemoryMarshal.Cast<byte, ulong>(shared.Slice(IndexOffset, 8 * P.D));

    internal Span<uint> Leaves(Span<byte> shared) => MemoryMarshal.Cast<byte, uint>(shared.Slice(IndexOffset + 8 * P.D, 4 * P.D));

    internal Span<uint> ForsTargets(Span<byte> shared) => MemoryMarshal.Cast<byte, uint>(shared.Slice(IndexOffset + 12 * P.D, 4 * P.K));

    internal int HtOffset => P.N * (1 + P.K * (1 + P.A));

    internal int LayerOffset(int layer) => HtOffset + layer * (P.Len + P.HPrime) * P.N;
}

/// <summary>
/// The algorithms of FIPS 205 written for batches: every group of hash calls that do not depend on one another
/// goes through an <see cref="ISlhDsaBatch"/> at full width. Generic over the batch types so that each family
/// gets its own compiled code.
/// </summary>
internal static class SlhDsaCore
{
    // ---------------------------------------------------------------- encodings

    /// <summary>base_2b of FIPS 205 Algorithm 4.</summary>
    internal static void Base2b(ReadOnlySpan<byte> x, int b, Span<int> output)
    {
        int index = 0, bits = 0;
        ulong total = 0;
        for (int o = 0; o < output.Length; o++)
        {
            while (bits < b)
            {
                total = (total << 8) | x[index++];
                bits += 8;
            }
            bits -= b;
            output[o] = (int)((total >> bits) & ((1UL << b) - 1));
            total &= (1UL << bits) - 1;
        }
    }

    /// <summary>The len base-w digits that WOTS+ signs for an n-byte message: digits and checksum (Algorithm 10).</summary>
    [SkipLocalsInit]
    internal static void WotsDigits(SlhDsaParameters p, ReadOnlySpan<byte> message, Span<int> digits)
    {
        int lgw = p.LgW, len1 = p.Len1, len2 = p.Len2, w = p.W;
        int checksum = 0;
        if (lgw == 4)
        {
            // All approved sets: two digits per byte.
            for (int i = 0; i < len1 / 2; i++)
            {
                int high = message[i] >> 4, low = message[i] & 15;
                digits[2 * i] = high;
                digits[2 * i + 1] = low;
                checksum += 30 - high - low;
            }
        }
        else
        {
            Base2b(message[..p.N], lgw, digits[..len1]);
            for (int i = 0; i < len1; i++) checksum += w - 1 - digits[i];
        }
        checksum <<= (8 - (len2 * lgw % 8)) % 8;
        int bytes = (len2 * lgw + 7) / 8;
        Span<byte> encoded = stackalloc byte[4];
        for (int i = bytes - 1, v = checksum; i >= 0; i--, v >>= 8) encoded[i] = (byte)v;
        Base2b(encoded[..bytes], lgw, digits.Slice(len1, len2));
    }

    /// <summary>Splits the message digest (Algorithm 19, lines 6 to 10): FORS leaves as global leaf indices, tree and leaf.</summary>
    [SkipLocalsInit]
    internal static void ParseDigest(SlhDsaParameters p, ReadOnlySpan<byte> digest, Span<uint> forsTargets, out ulong tree, out uint leaf)
    {
        Span<int> indices = stackalloc int[p.K];
        Base2b(digest[..p.MdBytes], p.A, indices);
        for (int i = 0; i < p.K; i++) forsTargets[i] = ((uint)i << p.A) + (uint)indices[i];
        int offset = p.MdBytes;
        ulong t = 0;
        for (int i = 0; i < p.TreeIndexBytes; i++) t = (t << 8) | digest[offset + i];
        int treeBits = p.H - p.HPrime;
        tree = treeBits == 0 ? 0 : treeBits >= 64 ? t : t & ((1UL << treeBits) - 1);
        offset += p.TreeIndexBytes;
        uint l = 0;
        for (int i = 0; i < p.LeafIndexBytes; i++) l = (l << 8) | digest[offset + i];
        leaf = l & ((1U << p.HPrime) - 1);
    }

    // ---------------------------------------------------------------- tree building blocks

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mask(int active) => active >= 32 ? uint.MaxValue : (1U << active) - 1;

    /// <summary>
    /// WOTS+ public keys compressed by T_l: the XMSS leaves <paramref name="start"/> to start + count - 1 of one tree
    /// (Algorithms 6 and 9). The (leaf, chain) pairs are flattened so that every batch is full; each batch runs the
    /// PRF and then the w - 1 steps of its chains in lockstep. For the leaf <paramref name="captureLeaf"/> every
    /// value of every chain is kept in <paramref name="capture"/> (chain i, step s at (i * w + s) * n), which is
    /// all that the WOTS+ signature of that leaf needs.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void WotsLeaves<TF>(ref TF f, ref readonly SlhDsaContext c, uint layer, ulong tree, uint start, int count,
        Span<byte> leaves, Span<byte> pkBuffer, long captureLeaf, Span<byte> capture)
        where TF : struct, ISlhDsaBatch
    {
        SlhDsaParameters p = c.P;
        int n = p.N, len = p.Len, w = p.W, width = f.Width;
        int prefix = SlhDsaHash.TlPrefix(p), stride = prefix + len * n, tlWidth = SlhDsaHash.TlWidth(p);
        int group = Math.Max(width, tlWidth);
        ReadOnlySpan<byte> skSeed = c.SkSeed;
        Span<int> slotLeaf = stackalloc int[16];
        Span<int> slotChain = stackalloc int[16];
        Span<byte> outputs = stackalloc byte[16 * 32];
        for (int g0 = 0; g0 < count; g0 += group)
        {
            int groupLeaves = Math.Min(group, count - g0);
            int total = groupLeaves * len;
            uint first = start + (uint)g0;
            for (int p0 = 0; p0 < total; p0 += width)
            {
                int active = Math.Min(width, total - p0);
                uint mask = Mask(active);
                bool capturing = false;
                for (int k = 0; k < width; k++)
                {
                    int pair = p0 + Math.Min(k, active - 1);
                    int leaf = pair / len, chain = pair - leaf * len;
                    slotLeaf[k] = leaf;
                    slotChain[k] = chain;
                    capturing |= first + leaf == captureLeaf;
                    f.SetAddress(k, layer, tree, SlhDsaAddressType.WotsPrf, first + (uint)leaf, (uint)chain, 0);
                    f.SetInput(k, skSeed);
                }
                f.Run(mask);
                if (capturing) Capture(ref f, slotLeaf, slotChain, active, (int)(captureLeaf - first), 0, w, n, capture);
                f.SetTypeAll(SlhDsaAddressType.WotsHash);
                for (int s = 1; s < w; s++)
                {
                    f.ChainAll();
                    f.SetHashAll((uint)(s - 1));
                    f.Run(mask);
                    if (capturing) Capture(ref f, slotLeaf, slotChain, active, (int)(captureLeaf - first), s, w, n, capture);
                }
                for (int k = 0; k < active; k++) f.GetOutput(k, pkBuffer.Slice(slotLeaf[k] * stride + prefix + slotChain[k] * n, n));
            }
            for (int l = 0; l < groupLeaves; l++)
                SlhDsaHash.WriteTlPrefix(in c, pkBuffer[(l * stride)..], layer, tree, SlhDsaAddressType.WotsPk, first + (uint)l);
            for (int l0 = 0; l0 < groupLeaves; l0 += tlWidth)
            {
                int take = Math.Min(tlWidth, groupLeaves - l0);
                SlhDsaHash.TlBatch(in c, pkBuffer[(l0 * stride)..], stride, take, outputs);
                outputs[..(take * n)].CopyTo(leaves[((g0 + l0) * n)..]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Capture<TF>(ref TF f, Span<int> slotLeaf, Span<int> slotChain, int active, int leaf, int step, int w, int n, Span<byte> capture)
        where TF : struct, ISlhDsaBatch
    {
        for (int k = 0; k < active; k++)
            if (slotLeaf[k] == leaf) f.GetOutput(k, capture.Slice((slotChain[k] * w + step) * n, n));
    }

    /// <summary>
    /// FORS leaves with global indices <paramref name="g0"/> to g0 + count - 1 (Algorithms 14 and 15 at height 0):
    /// a PRF and an F per leaf, in batches. The private value of a leaf named in <paramref name="targets"/> (one per
    /// tree) goes to its place in the FORS signature.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void ForsLeaves<TF>(ref TF f, ref readonly SlhDsaContext c, ulong tree, uint keyPair, uint g0, int count,
        Span<byte> leaves, ReadOnlySpan<uint> targets, Span<byte> forsSignature)
        where TF : struct, ISlhDsaBatch
    {
        SlhDsaParameters p = c.P;
        int n = p.N, a = p.A, width = f.Width, stride = (a + 1) * n;
        ReadOnlySpan<byte> skSeed = c.SkSeed;
        for (int p0 = 0; p0 < count; p0 += width)
        {
            int active = Math.Min(width, count - p0);
            uint mask = Mask(active);
            for (int k = 0; k < width; k++)
            {
                uint g = g0 + (uint)(p0 + Math.Min(k, active - 1));
                f.SetAddress(k, 0, tree, SlhDsaAddressType.ForsPrf, keyPair, 0, g);
                f.SetInput(k, skSeed);
            }
            f.Run(mask);
            for (int k = 0; k < active; k++)
            {
                uint g = g0 + (uint)(p0 + k);
                int t = (int)(g >> a);
                if (targets[t] == g) f.GetOutput(k, forsSignature.Slice(t * stride, n));
            }
            f.SetTypeAll(SlhDsaAddressType.ForsTree);
            f.ChainAll();
            f.Run(mask);
            for (int k = 0; k < active; k++) f.GetOutput(k, leaves.Slice((p0 + k) * n, n));
        }
    }

    /// <summary>
    /// Reduces <paramref name="count"/> consecutive nodes at height <paramref name="z0"/> (the first with tree index
    /// <paramref name="index0"/>) by <paramref name="levels"/> levels, in place, level by level with full batches of
    /// H. Before each level, the siblings of the paths to the <paramref name="targets"/> (global leaf indices) are
    /// copied to the authentication paths: target t, height z at t * authStride + authOffset + z * n.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Reduce<TH>(ref TH h, ref readonly SlhDsaContext c, uint layer, ulong tree, uint type, uint keyPair,
        Span<byte> nodes, int count, uint index0, int z0, int levels, ReadOnlySpan<uint> targets, Span<byte> auth, int authStride, int authOffset)
        where TH : struct, ISlhDsaBatch
    {
        int n = c.P.N, width = h.Width;
        for (int level = 0; level < levels; level++)
        {
            int z = z0 + level;
            for (int t = 0; t < targets.Length; t++)
            {
                uint sibling = (targets[t] >> z) ^ 1;
                if (sibling - index0 < (uint)count)
                    nodes.Slice((int)(sibling - index0) * n, n).CopyTo(auth.Slice(t * authStride + authOffset + z * n, n));
            }
            int half = count >> 1;
            uint parent0 = index0 >> 1;
            for (int i0 = 0; i0 < half; i0 += width)
            {
                int active = Math.Min(width, half - i0);
                for (int k = 0; k < width; k++)
                {
                    int i = i0 + Math.Min(k, active - 1);
                    h.SetAddress(k, layer, tree, type, keyPair, (uint)(z + 1), parent0 + (uint)i);
                    h.SetInput(k, nodes.Slice(2 * i * n, n), nodes.Slice((2 * i + 1) * n, n));
                }
                h.Run(Mask(active));
                for (int k = 0; k < active; k++) h.GetOutput(k, nodes.Slice((i0 + k) * n, n));
            }
            count = half;
            index0 = parent0;
        }
    }

    // ---------------------------------------------------------------- key generation and signing

    /// <summary>Runs one work item of the plan (see <see cref="SlhDsaPlan"/>).</summary>
    internal static void RunItem<TF, TH>(ref TF f, ref TH h, ref readonly SlhDsaContext c, in SlhDsaPlan plan, int item,
        Span<byte> signature, Span<byte> shared, Span<byte> worker)
        where TF : struct, ISlhDsaBatch
        where TH : struct, ISlhDsaBatch
    {
        SlhDsaParameters p = c.P;
        int n = p.N;
        if (item < plan.ForsChunks)
        {
            ReadOnlySpan<uint> targets = plan.ForsTargets(shared);
            ulong tree = plan.Trees(shared)[0];
            uint keyPair = plan.Leaves(shared)[0];
            int a = p.A, bits = plan.ForsChunkBits;
            uint g0;
            int count, roots;
            if (bits == a)
            {
                int t0 = item * plan.ForsTreesPerChunk;
                roots = Math.Min(plan.ForsTreesPerChunk, p.K - t0);
                g0 = (uint)t0 << a;
                count = roots << a;
            }
            else
            {
                roots = 1;
                g0 = (uint)item << bits;
                count = 1 << bits;
            }
            Span<byte> forsSignature = signature.Slice(n, p.K * (a + 1) * n);
            Span<byte> leaves = worker[..(count * n)];
            ForsLeaves(ref f, in c, tree, keyPair, g0, count, leaves, targets, forsSignature);
            Reduce(ref h, in c, 0, tree, SlhDsaAddressType.ForsTree, keyPair, leaves, count, g0, 0, bits, targets, forsSignature, (a + 1) * n, n);
            leaves[..(roots * n)].CopyTo(shared.Slice(plan.ForsUpperOffset + (int)(g0 >> bits) * n, roots * n));
        }
        else
        {
            int index = item - plan.ForsChunks;
            int li = index / plan.XmssChunks, chunk = index - li * plan.XmssChunks;
            uint layer = (uint)(plan.FirstLayer + li);
            int bits = plan.XmssChunkBits, count = 1 << bits;
            uint start = (uint)chunk << bits;
            ulong tree = plan.KeyGeneration ? 0 : plan.Trees(shared)[li];
            long captureLeaf = plan.KeyGeneration ? -1 : plan.Leaves(shared)[li];
            Span<byte> leaves = worker[..(count * n)];
            Span<byte> pkBuffer = worker.Slice(count * n, plan.Group * plan.PkStride);
            Span<byte> capture = shared.Slice(plan.CaptureOffset + li * plan.CaptureLayerBytes, plan.CaptureLayerBytes);
            WotsLeaves(ref f, in c, layer, tree, start, count, leaves, pkBuffer, captureLeaf, capture);
            if (plan.KeyGeneration)
                Reduce(ref h, in c, layer, tree, SlhDsaAddressType.Tree, 0, leaves, count, start, 0, bits, default, default, 0, 0);
            else
            {
                Span<byte> auth = signature.Slice(plan.LayerOffset(li) + p.Len * n, p.HPrime * n);
                Reduce(ref h, in c, layer, tree, SlhDsaAddressType.Tree, 0, leaves, count, start, 0, bits, plan.Leaves(shared).Slice(li, 1), auth, 0, 0);
            }
            leaves[..n].CopyTo(shared.Slice(plan.XmssUpperOffset + (li * plan.XmssChunks + chunk) * n, n));
        }
    }

    /// <summary>
    /// What is left after all items: the levels above the chunk roots, the FORS public key, the WOTS+ signatures
    /// from the captured chains. For key generation, the root is left at the start of the XMSS upper area.
    /// </summary>
    [SkipLocalsInit]
    internal static void Finish<TH>(ref TH h, ref readonly SlhDsaContext c, in SlhDsaPlan plan, Span<byte> signature, Span<byte> shared)
        where TH : struct, ISlhDsaBatch
    {
        SlhDsaParameters p = c.P;
        int n = p.N, hp = p.HPrime, xmssLevels = hp - plan.XmssChunkBits;
        if (plan.KeyGeneration)
        {
            Span<byte> upper = shared.Slice(plan.XmssUpperOffset, plan.XmssChunks * n);
            Reduce(ref h, in c, (uint)plan.FirstLayer, 0, SlhDsaAddressType.Tree, 0, upper, plan.XmssChunks, 0, plan.XmssChunkBits, xmssLevels, default, default, 0, 0);
            return;
        }
        ReadOnlySpan<uint> targets = plan.ForsTargets(shared);
        ReadOnlySpan<ulong> trees = plan.Trees(shared);
        ReadOnlySpan<uint> leaves = plan.Leaves(shared);
        int a = p.A, k = p.K;
        Span<byte> forsUpper = shared.Slice(plan.ForsUpperOffset, plan.ForsUpper * n);
        Span<byte> forsSignature = signature.Slice(n, k * (a + 1) * n);
        Reduce(ref h, in c, 0, trees[0], SlhDsaAddressType.ForsTree, leaves[0], forsUpper, plan.ForsUpper, 0, plan.ForsChunkBits, a - plan.ForsChunkBits, targets, forsSignature, (a + 1) * n, n);
        int prefix = SlhDsaHash.TlPrefix(p);
        Span<byte> tl = shared.Slice(plan.ForsTlOffset, prefix + k * n);
        SlhDsaHash.WriteTlPrefix(in c, tl, 0, trees[0], SlhDsaAddressType.ForsRoots, leaves[0]);
        forsUpper[..(k * n)].CopyTo(tl[prefix..]);
        Span<byte> message = stackalloc byte[32];
        SlhDsaHash.TlSingle(in c, tl, message);

        Span<int> digits = stackalloc int[p.Len];
        int w = p.W;
        for (int li = 0; li < p.D; li++)
        {
            Span<byte> upper = shared.Slice(plan.XmssUpperOffset + li * plan.XmssChunks * n, plan.XmssChunks * n);
            Span<byte> auth = signature.Slice(plan.LayerOffset(li) + p.Len * n, hp * n);
            Reduce(ref h, in c, (uint)li, trees[li], SlhDsaAddressType.Tree, 0, upper, plan.XmssChunks, 0, plan.XmssChunkBits, xmssLevels, leaves.Slice(li, 1), auth, 0, 0);
            WotsDigits(p, message, digits);
            ReadOnlySpan<byte> capture = shared.Slice(plan.CaptureOffset + li * plan.CaptureLayerBytes, plan.CaptureLayerBytes);
            Span<byte> wots = signature.Slice(plan.LayerOffset(li), p.Len * n);
            for (int i = 0; i < p.Len; i++) capture.Slice((i * w + digits[i]) * n, n).CopyTo(wots.Slice(i * n, n));
            upper[..n].CopyTo(message);
        }
    }

    /// <summary>Runs the items of a plan on one thread or on several, then finishes.</summary>
    internal static void Execute<TF, TH>(SlhDsaPrivateKey key, SlhDsaPlan plan, Span<byte> signature, byte[] scratch, int threads)
        where TF : struct, ISlhDsaBatch
        where TH : struct, ISlhDsaBatch
    {
        ref readonly SlhDsaContext c = ref key.Context;
        Span<byte> shared = scratch.AsSpan(0, plan.SharedBytes);
        TH h = default;
        h.Init(in c, true);
        if (threads <= 1 || plan.Items <= 1)
        {
            TF f = default;
            f.Init(in c, false);
            Span<byte> worker = scratch.AsSpan(plan.SharedBytes, plan.WorkerBytes);
            for (int item = 0; item < plan.Items; item++) RunItem(ref f, ref h, in c, in plan, item, signature, shared, worker);
            ClearBatch(ref f);
        }
        else
        {
            // Spans cannot enter the worker delegates: the signature is built in the scratch array and copied.
            int sigOffset = plan.SharedBytes + plan.WorkerBytes;
            int sigLength = plan.KeyGeneration ? 0 : key.Parameters.SignatureSize;
            Parallel.For(0, plan.Items, new ParallelOptions { MaxDegreeOfParallelism = threads },
                () => ArrayPool<byte>.Shared.Rent(plan.WorkerBytes),
                (item, _, worker) =>
                {
                    ref readonly SlhDsaContext ctx = ref key.Context;
                    TF f = default;
                    f.Init(in ctx, false);
                    TH hh = default;
                    hh.Init(in ctx, true);
                    RunItem(ref f, ref hh, in ctx, in plan, item, scratch.AsSpan(sigOffset, sigLength), scratch.AsSpan(0, plan.SharedBytes), worker.AsSpan(0, plan.WorkerBytes));
                    ClearBatch(ref f);
                    ClearBatch(ref hh);
                    return worker;
                },
                worker =>
                {
                    CryptographicOperations.ZeroMemory(worker.AsSpan(0, plan.WorkerBytes));
                    ArrayPool<byte>.Shared.Return(worker);
                });
            // R (the first n bytes) was written by the caller; the items wrote the rest.
            if (sigLength > 0) scratch.AsSpan(sigOffset + key.Parameters.N, sigLength - key.Parameters.N).CopyTo(signature[key.Parameters.N..]);
        }
        Finish(ref h, in c, in plan, signature, shared);
        ClearBatch(ref h);
    }

    /// <summary>The scratch bytes that <see cref="Execute"/> needs for a plan.</summary>
    internal static int ScratchBytes(in SlhDsaPlan plan, int threads) =>
        plan.SharedBytes + plan.WorkerBytes + (threads > 1 && !plan.KeyGeneration ? plan.P.SignatureSize : 0);

    private static void ClearBatch<T>(ref T batch) where T : struct, ISlhDsaBatch
    {
        if (typeof(T) == typeof(SlhDsaShakeBatch)) Unsafe.As<T, SlhDsaShakeBatch>(ref batch).Clear();
        else if (typeof(T) == typeof(SlhDsaSha256Batch)) Unsafe.As<T, SlhDsaSha256Batch>(ref batch).Clear();
        else if (typeof(T) == typeof(SlhDsaSha512Batch)) Unsafe.As<T, SlhDsaSha512Batch>(ref batch).Clear();
    }

    // ---------------------------------------------------------------- verification

    /// <summary>
    /// The WOTS+ public key from a signature (Algorithm 8, lines 9 to 13): chains of different lengths, scheduled
    /// so that a slot whose chain ends takes the next chain at once.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void WotsPkFromSig<TF>(ref TF f, SlhDsaParameters p, uint layer, ulong tree, uint keyPair,
        ReadOnlySpan<byte> wotsSignature, ReadOnlySpan<int> digits, Span<byte> pk)
        where TF : struct, ISlhDsaBatch
    {
        int n = p.N, len = p.Len, last = p.W - 1, width = f.Width;
        Span<int> slotChain = stackalloc int[16];
        Span<int> slotStep = stackalloc int[16];
        // Longest chains first (smallest digit), so that the last rounds are not left with a few long chains;
        // chains that are already complete are copied at once. A counting sort over the w digit values.
        Span<int> order = stackalloc int[len];
        Span<int> start = stackalloc int[17];
        start.Clear();
        for (int i = 0; i < len; i++) start[digits[i] + 1]++;
        for (int d = 1; d <= last; d++) start[d] += start[d - 1];
        int pending = 0;
        for (int i = 0; i < len; i++)
        {
            if (digits[i] == last) wotsSignature.Slice(i * n, n).CopyTo(pk.Slice(i * n, n));
            else
            {
                order[start[digits[i]]++] = i;
                pending++;
            }
        }
        int next = 0;
        uint busy = 0;
        while (true)
        {
            for (int k = 0; k < width && next < pending; k++)
            {
                if ((busy >> k & 1) != 0) continue;
                int i = order[next++];
                f.SetAddress(k, layer, tree, SlhDsaAddressType.WotsHash, keyPair, (uint)i, (uint)digits[i]);
                f.SetInput(k, wotsSignature.Slice(i * n, n));
                slotChain[k] = i;
                slotStep[k] = digits[i];
                busy |= 1U << k;
            }
            if (busy == 0) break;
            f.Run(busy);
            for (uint bits = busy; bits != 0; bits &= bits - 1)
            {
                int k = BitOperations.TrailingZeroCount(bits);
                int step = ++slotStep[k];
                if (step == last)
                {
                    f.GetOutput(k, pk.Slice(slotChain[k] * n, n));
                    busy &= ~(1U << k);
                }
                else
                {
                    f.Chain(k);
                    f.SetHash(k, (uint)step);
                }
            }
        }
    }

    /// <summary>slh_verify_internal of FIPS 205 Algorithm 20.</summary>
    [SkipLocalsInit]
    internal static bool Verify<TF, TH>(ref readonly SlhDsaContext c, scoped in SlhDsaMessage message, ReadOnlySpan<byte> signature)
        where TF : struct, ISlhDsaBatch
        where TH : struct, ISlhDsaBatch
    {
        SlhDsaParameters p = c.P;
        if (signature.Length != p.SignatureSize) return false;
        int n = p.N, a = p.A, k = p.K, hp = p.HPrime;
        Span<byte> digest = stackalloc byte[64];
        SlhDsaHash.HMsg(p, signature[..n], c.PkSeed, c.PkRoot, message, digest);
        Span<uint> targets = stackalloc uint[k];
        ParseDigest(p, digest, targets, out ulong tree, out uint leaf);

        TF f = default;
        f.Init(in c, false);
        TH h = default;
        h.Init(in c, true);

        // FORS public key (Algorithm 17): the k paths climb together, level by level.
        int prefix = SlhDsaHash.TlPrefix(p), stride = (a + 1) * n;
        Span<byte> tl = stackalloc byte[prefix + Math.Max(k, p.Len) * n];
        Span<byte> nodes = tl.Slice(prefix, k * n);
        ReadOnlySpan<byte> fors = signature.Slice(n, k * stride);
        for (int i0 = 0; i0 < k; i0 += f.Width)
        {
            int active = Math.Min(f.Width, k - i0);
            for (int s = 0; s < active; s++)
            {
                int i = i0 + s;
                f.SetAddress(s, 0, tree, SlhDsaAddressType.ForsTree, leaf, 0, targets[i]);
                f.SetInput(s, fors.Slice(i * stride, n));
            }
            f.Run(Mask(active));
            for (int s = 0; s < active; s++) f.GetOutput(s, nodes.Slice((i0 + s) * n, n));
        }
        for (int z = 1; z <= a; z++)
        {
            for (int i0 = 0; i0 < k; i0 += h.Width)
            {
                int active = Math.Min(h.Width, k - i0);
                for (int s = 0; s < active; s++)
                {
                    int i = i0 + s;
                    ReadOnlySpan<byte> node = nodes.Slice(i * n, n), auth = fors.Slice(i * stride + z * n, n);
                    h.SetAddress(s, 0, tree, SlhDsaAddressType.ForsTree, leaf, (uint)z, targets[i] >> z);
                    if ((targets[i] >> (z - 1) & 1) == 0) h.SetInput(s, node, auth);
                    else h.SetInput(s, auth, node);
                }
                h.Run(Mask(active));
                for (int s = 0; s < active; s++) h.GetOutput(s, nodes.Slice((i0 + s) * n, n));
            }
        }
        SlhDsaHash.WriteTlPrefix(in c, tl, 0, tree, SlhDsaAddressType.ForsRoots, leaf);
        Span<byte> root = stackalloc byte[32];
        SlhDsaHash.TlSingle(in c, tl[..(prefix + k * n)], root);

        // Hypertree (Algorithms 11 and 13).
        Span<int> digits = stackalloc int[p.Len];
        Span<byte> pk = tl.Slice(prefix, p.Len * n);
        ReadOnlySpan<byte> ht = signature[(n * (1 + k * (a + 1)))..];
        for (int layer = 0; layer < p.D; layer++)
        {
            ReadOnlySpan<byte> xmss = ht.Slice(layer * (p.Len + hp) * n, (p.Len + hp) * n);
            WotsDigits(p, root, digits);
            WotsPkFromSig(ref f, p, (uint)layer, tree, leaf, xmss[..(p.Len * n)], digits, pk);
            SlhDsaHash.WriteTlPrefix(in c, tl, (uint)layer, tree, SlhDsaAddressType.WotsPk, leaf);
            SlhDsaHash.TlSingle(in c, tl[..(prefix + p.Len * n)], root);
            for (int z = 1; z <= hp; z++)
            {
                ReadOnlySpan<byte> auth = xmss.Slice((p.Len + z - 1) * n, n);
                h.SetAddress(0, (uint)layer, tree, SlhDsaAddressType.Tree, 0, (uint)z, leaf >> z);
                if ((leaf >> (z - 1) & 1) == 0) h.SetInput(0, root[..n], auth);
                else h.SetInput(0, auth, root[..n]);
                h.Run(1);
                h.GetOutput(0, root);
            }
            leaf = (uint)(tree & ((1UL << hp) - 1));
            tree >>= hp;
        }
        return root[..n].SequenceEqual(c.PkRoot);
    }
}
