// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;

namespace Nethermind.PQ.Xmss;

/// <summary>
/// One complete Merkle tree of XMSS: all nodes of all levels (eight words each; level 0 holds the leaves), up to height
/// 20, which is 64 MiB. Signing reads the authentication path.
/// </summary>
internal sealed class XmssTree
{
    private readonly uint[][] _levels;

    private XmssTree(int height, uint[][] levels)
    {
        Height = height; _levels = levels;
    }

    internal int Height { get; }

    /// <summary>The root as eight words.</summary>
    internal ReadOnlySpan<uint> Root => _levels[Height].AsSpan(0, 8);

    /// <summary>Computes the tree of the given layer and tree address: chunks of 2^k leaves in parallel if allowed, then the levels above.</summary>
    internal static XmssTree Build(XmssHasher hasher, uint layer, ulong tree, int height, int maxDegreeOfParallelism)
    {
        int k = Math.Min(height, 6);
        uint[][] levels = new uint[height + 1][];
        for (int level = 0; level <= height; level++) levels[level] = GC.AllocateUninitializedArray<uint>(8 << (height - level));
        int chunks = 1 << (height - k);

        void Chunk(int chunk)
        {
            uint first = (uint)chunk << k;
            uint[] nodes = ArrayPool<uint>.Shared.Rent(XmssEngine.SubtreeWords(k));
            try
            {
                XmssEngine.ComputeSubtree(hasher, layer, tree, first, k, nodes);
                for (int level = 0; level <= k; level++)
                {
                    int count = 1 << (k - level);
                    nodes.AsSpan(XmssEngine.LevelOffset(k, level) * 8, count * 8).CopyTo(levels[level].AsSpan((int)(first >> level) * 8));
                }
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(nodes);
            }
        }

        int threads = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (threads == 1 || chunks == 1)
        {
            for (int chunk = 0; chunk < chunks; chunk++) Chunk(chunk);
        }
        else
        {
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = threads }, Chunk);
        }
        for (int level = k; level < height; level++)
            XmssEngine.Parents(hasher, layer, tree, (uint)level, 0, 1 << (height - level - 1), levels[level], levels[level + 1]);
        return new XmssTree(height, levels);
    }

    /// <summary>Writes the authentication path of a leaf: the sibling of each node on the way to the root, 32 bytes each.</summary>
    internal void AuthPath(uint leaf, Span<byte> path)
    {
        for (int level = 0; level < Height; level++)
            XmssHasher.ToBytes(_levels[level].AsSpan((int)((leaf >> level) ^ 1) * 8, 8), path.Slice(level * XmssLayout.N, XmssLayout.N));
    }

    internal void RootBytes(Span<byte> root) => XmssHasher.ToBytes(Root, root);
}
