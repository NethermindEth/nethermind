// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Security.Cryptography;

namespace Nethermind.PQ.Lms;

/// <summary>
/// The Merkle tree of one LMS key: every node from level <see cref="CacheHeight"/> upwards (level 0 holds the leaves).
/// Up to height 20 the whole tree is kept, so that signing reads the path; for height 25 the lowest five levels are
/// recomputed from the 32 leaves of the subtree when a path is needed, which keeps the tree at 64 MiB.
/// </summary>
internal sealed class LmsTree
{
    private readonly byte[][] _levels;

    private LmsTree(int n, int height, int cacheHeight, byte[][] levels, byte[] digest)
    {
        N = n; Height = height; CacheHeight = cacheHeight; _levels = levels; Digest = digest;
    }

    internal int N { get; }
    internal int Height { get; }
    internal int CacheHeight { get; }

    /// <summary>The SHA-256 of what <see cref="Export"/> writes.</summary>
    /// <remarks>Computed once: the checksum of an exported state covers the tree through it, so an export does not hash the tree.</remarks>
    internal byte[] Digest { get; }

    /// <summary>The lowest level that is stored: the whole tree up to height 20.</summary>
    internal static int DefaultCacheHeight(int height) => Math.Max(0, height - 20);

    internal ReadOnlySpan<byte> Root => _levels[Height - CacheHeight].AsSpan(0, N);

    /// <summary>The number of bytes of the stored levels.</summary>
    internal int StoredBytes
    {
        get
        {
            int total = 0;
            foreach (byte[] level in _levels) total += level.Length;
            return total;
        }
    }

    private static byte[][] Allocate(int n, int height, int cacheHeight)
    {
        byte[][] levels = new byte[height - cacheHeight + 1][];
        for (int level = cacheHeight; level <= height; level++) levels[level - cacheHeight] = GC.AllocateUninitializedArray<byte>(n << (height - level));
        return levels;
    }

    /// <summary>Computes the whole tree: chunks of 2^k leaves, in parallel if allowed, then the few levels above them.</summary>
    internal static LmsTree Build(in LmsKeyMaterial key, int maxDegreeOfParallelism, int cacheHeight = -1)
    {
        int n = key.N, h = key.Lms.Height, c = cacheHeight < 0 ? DefaultCacheHeight(h) : cacheHeight;
        int k = Math.Max(Math.Min(h, 6), c);
        byte[][] levels = Allocate(n, h, c);
        int chunks = 1 << (h - k);
        LmsKeyMaterial material = key;

        void Chunk(int chunk)
        {
            uint first = (uint)chunk << k;
            byte[] nodes = ArrayPool<byte>.Shared.Rent(LmsEngine.SubtreeBytes(n, k));
            uint[] messages = ArrayPool<uint>.Shared.Rent(LmsEngine.PublicKeyMessageWords(material.Ots));
            try
            {
                LmsEngine.ComputeSubtree(material, first, k, nodes, messages);
                for (int level = c; level <= k; level++)
                {
                    int count = 1 << (k - level);
                    nodes.AsSpan(LmsEngine.LevelOffset(k, level) * n, count * n).CopyTo(levels[level - c].AsSpan((int)(first >> level) * n));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(nodes);
                ArrayPool<uint>.Shared.Return(messages);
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
        for (int level = k; level < h; level++)
        {
            int count = 1 << (h - level - 1);
            LmsEngine.ComputeParents(key.Identifier, n, 1u << (h - level - 1), count, levels[level - c], levels[level + 1 - c]);
        }
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (byte[] level in levels) hash.AppendData(level);
        return new LmsTree(n, h, c, levels, hash.GetHashAndReset());
    }

    /// <summary>Writes the Merkle path of leaf q: the sibling of each node on the way to the root, h nodes of n bytes.</summary>
    internal void AuthPath(in LmsKeyMaterial key, uint q, Span<byte> path)
    {
        int n = N, c = CacheHeight;
        if (c > 0)
        {
            uint sub = q >> c;
            byte[] nodes = ArrayPool<byte>.Shared.Rent(LmsEngine.SubtreeBytes(n, c));
            uint[] messages = ArrayPool<uint>.Shared.Rent(LmsEngine.PublicKeyMessageWords(key.Ots));
            try
            {
                LmsEngine.ComputeSubtree(key, sub << c, c, nodes, messages);
                for (int level = 0; level < c; level++)
                {
                    int index = (int)((q >> level) ^ 1) - (int)((sub << c) >> level);
                    nodes.AsSpan((LmsEngine.LevelOffset(c, level) + index) * n, n).CopyTo(path[(level * n)..]);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(nodes);
                ArrayPool<uint>.Shared.Return(messages);
            }
        }
        for (int level = c; level < Height; level++)
            _levels[level - c].AsSpan((int)((q >> level) ^ 1) * n, n).CopyTo(path[(level * n)..]);
    }

    /// <summary>Writes the stored levels, lowest first.</summary>
    internal void Export(Span<byte> output)
    {
        int offset = 0;
        foreach (byte[] level in _levels) { level.CopyTo(output[offset..]); offset += level.Length; }
    }

    /// <summary>Reads levels written by <see cref="Export"/>; <paramref name="digest"/> is their SHA-256.</summary>
    internal static LmsTree Import(int n, int height, ReadOnlySpan<byte> data, byte[] digest)
    {
        int c = DefaultCacheHeight(height);
        byte[][] levels = Allocate(n, height, c);
        int offset = 0;
        foreach (byte[] level in levels) { data.Slice(offset, level.Length).CopyTo(level); offset += level.Length; }
        return new LmsTree(n, height, c, levels, digest);
    }

    internal static int ExportedBytes(int n, int height)
    {
        int c = DefaultCacheHeight(height);
        return n * ((2 << (height - c)) - 1);
    }
}
