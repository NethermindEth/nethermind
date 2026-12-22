// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;
using static Nethermind.PQ.Ethereum.LeanXmss.LeanXmssCore;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>A stateful leanXMSS signing key for the first 2^b leaf indices.</summary>
/// <remarks>
/// <para>The pruning parameter b is between 0 and 32. Generating the full tree (b = 32) hashes all 2^32 one-time keys.
/// Save b with the seed. Use a fresh, independent seed for every new key, including when increasing b.</para>
/// <para>Never sign two messages at one index. Persist the next unused index before releasing a signature and
/// restore it when importing the seed. The in-memory check alone cannot protect against restarts or other signers.</para>
/// </remarks>
public sealed class LeanXmssPrivateKey : IDisposable
{
    private const int Cached = 10;
    private const uint BlockMask = (1u << Cached) - 1;

    private readonly byte[] _seed;
    private readonly byte[] _prf = new byte[LeanXmss.SeedSize];
    private readonly byte[] _publicKey = new byte[LeanXmss.PublicKeySize];
    private readonly Lock _gate = new();
    private readonly byte[] _lastMessage = new byte[LeanXmss.MessageSize];
    private long _lastIndex;
    private bool _canRepeat;
    private TreeLevels? _upper;
    private TreeLevels? _lower;
    private uint _block;

    /// <summary>The original pruning parameter b, in index bits. Save it with the seed for restoration.</summary>
    public int IndexBits { get; }

    /// <summary>The last leaf belonging to this key, inclusive.</summary>
    public uint FinalIndex => (uint)((1L << IndexBits) - 1);

    /// <summary>The 40-byte public key, public parameter followed by root.</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The last signed index, initially one below the first unused index.</summary>
    public long LastIndex { get { lock (_gate) return _lastIndex; } }

    private LeanXmssPrivateKey(int b, ReadOnlySpan<byte> seed, long firstUnusedIndex, int maxDegreeOfParallelism)
    {
        if (seed.Length != LeanXmss.SeedSize) throw new ArgumentException("A seed is 32 bytes.", nameof(seed));
        ArgumentOutOfRangeException.ThrowIfNegative(b);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(b, Height);
        ArgumentOutOfRangeException.ThrowIfNegative(firstUnusedIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstUnusedIndex, 1L << b);
        IndexBits = b;
        _lastIndex = firstUnusedIndex - 1;
        _seed = seed.ToArray();
        try
        {
            Derive(_seed, FinalIndex, _publicKey.AsSpan(0, N), _prf);
            BuildKey(maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Generates a key for indices 0 through 2^b − 1 using operating system randomness.</summary>
    /// <param name="b">Number of index bits, from 0 to 32.</param>
    /// <param name="maxDegreeOfParallelism">Threads for key generation. Zero or less uses all processors.</param>
    public static LeanXmssPrivateKey GeneratePruned(int b, int maxDegreeOfParallelism = 1)
    {
        Span<byte> seed = stackalloc byte[LeanXmss.SeedSize];
        RandomNumberGenerator.Fill(seed);
        try { return new LeanXmssPrivateKey(b, seed, 0, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Derives a key for indices 0 through 2^b − 1 from a 32-byte seed.</summary>
    /// <param name="b">Number of index bits, from 0 to 32. Restore with the original value.</param>
    /// <param name="seed">A fresh uniformly random seed, or the original seed when restoring this key.</param>
    /// <param name="firstUnusedIndex">Lowest index still available, or 2^b for an exhausted key. Omit only for a new key.</param>
    /// <param name="maxDegreeOfParallelism">Threads for key generation. Zero or less uses all processors.</param>
    public static LeanXmssPrivateKey FromSeed(int b, ReadOnlySpan<byte> seed, long firstUnusedIndex = 0,
        int maxDegreeOfParallelism = 1) =>
        new(b, seed, firstUnusedIndex, maxDegreeOfParallelism);

    /// <summary>Copies the 32-byte seed. Also persist the original b and the next unused index.</summary>
    public void ExportSeed(Span<byte> destination)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_upper is null, this);
            _seed.CopyTo(destination);
        }
    }

    /// <summary>Signs a 40-byte message under the one-time key at index, writing a 2,264-byte signature.</summary>
    /// <exception cref="InvalidOperationException">This or a higher index was used. Only an exact retry is allowed.</exception>
    public void Sign(uint index, ReadOnlySpan<byte> message, Span<byte> signature)
    {
        if (message.Length != LeanXmss.MessageSize) throw new ArgumentException("A message is 40 bytes.", nameof(message));
        if (signature.Length < LeanXmss.SignatureSize) throw new ArgumentException("A signature is 2,264 bytes.", nameof(signature));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, FinalIndex);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_upper is null, this);
            if (index < _lastIndex || (index == _lastIndex && (!_canRepeat || !message.SequenceEqual(_lastMessage))))
                throw new InvalidOperationException("This index or a higher one has already signed.");

            // Snapshot before writing any output. The caller's message may overlap the signature.
            if (index != _lastIndex)
            {
                _lastIndex = index;
                message.CopyTo(_lastMessage);
                _canRepeat = true;
            }

            uint block = index >> Cached;
            if (_lower is null || _block != block)
            {
                TreeLevels scratch = _lower ?? NewBlock();
                _lower = null;
                _lower = BuildBlock(scratch, block, 1);
                _block = block;
            }
            LeanXmssCore.Sign(_publicKey, _seed, _prf, index, _lastMessage, signature);
            _lower.CopyPath(index & BlockMask, signature[PathOffset..]);
            _upper.CopyPath(block, signature[(PathOffset + Cached * N)..]);
        }
    }

    /// <summary>Clears the secret material and releases the tree cache.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            CryptographicOperations.ZeroMemory(_seed);
            CryptographicOperations.ZeroMemory(_prf);
            CryptographicOperations.ZeroMemory(_lastMessage);
            _upper = _lower = null;
        }
    }

    private TreeLevels NewBlock() => new(0, Cached, (int)Math.Min(FinalIndex, BlockMask) + 1);

    // Keep levels 10 through 32 and one 1,024-leaf block below them. Each worker can reuse its
    // block scratch across the whole key, including a full-height tree.
    private void BuildKey(int threads)
    {
        int blocks = (int)(FinalIndex >> Cached) + 1;
        TreeLevels upper = new(Cached, Height, blocks);
        if (blocks == 1)
        {
            _lower = BuildBlock(NewBlock(), 0, threads);
            _lower.Root.CopyTo(upper.LeafAt(0));
        }
        else
        {
            Parallel.For(0, blocks, new ParallelOptions { MaxDegreeOfParallelism = threads },
                NewBlock, (i, _, scratch) =>
                {
                    BuildBlock(scratch, (uint)i, 1).Root.CopyTo(upper.LeafAt(i));
                    return scratch;
                }, static _ => { });
        }
        upper.Build(_publicKey.AsSpan(0, N), _seed, 0);
        upper.Root.CopyTo(_publicKey.AsSpan(N));
        _upper = upper;
    }

    private TreeLevels BuildBlock(TreeLevels block, uint number, int threads)
    {
        uint first = number << Cached;
        int groups = (block.LeafCount + 7) / 8;
        void Fill(int group) =>
            Leaves(_publicKey.AsSpan(0, N), _seed, first + 8 * (uint)group, block.LeavesAt(8 * group, Math.Min(8, block.LeafCount - 8 * group)));
        if (threads == 1)
        {
            for (int group = 0; group < groups; group++) Fill(group);
        }
        else Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads }, Fill);
        block.Build(_publicKey.AsSpan(0, N), _seed, first);
        return block;
    }

    // Above the populated subtree, each level has one real node and one surrogate on its right.
    private sealed class TreeLevels
    {
        private readonly byte[][] _levels;
        private readonly int _bottom;
        internal int LeafCount { get; }

        internal TreeLevels(int bottom, int top, int leafCount)
        {
            _bottom = bottom;
            LeafCount = leafCount;
            _levels = new byte[top - bottom + 1][];
            for (int i = 0; i < _levels.Length - 1; i++)
                _levels[i] = new byte[Math.Max(2, leafCount >> i) * N];
            _levels[^1] = new byte[N];
        }

        internal Span<byte> LeafAt(int offset) => LeavesAt(offset, 1);
        internal Span<byte> LeavesAt(int offset, int count) => _levels[0].AsSpan(offset * N, count * N);
        internal ReadOnlySpan<byte> Root => _levels[^1];

        internal void Build(ReadOnlySpan<byte> parameter, ReadOnlySpan<byte> seed, uint first)
        {
            for (int i = 0; i < _levels.Length - 1; i++)
            {
                Span<byte> level = _levels[i];
                int pairs = LeafCount >> (i + 1);
                if (pairs == 0)
                {
                    MissingNode(parameter, seed, _bottom + i, level[N..]);
                    pairs = 1;
                }
                first >>= 1;
                Nodes(parameter, _bottom + i + 1, first, level[..(pairs * 2 * N)], _levels[i + 1].AsSpan(0, pairs * N));
            }
        }

        internal void CopyPath(uint index, Span<byte> path)
        {
            for (int i = 0; i < _levels.Length - 1; i++)
            {
                uint sibling = (index >> i) ^ 1;
                _levels[i].AsSpan((int)sibling * N, N).CopyTo(path[(i * N)..]);
            }
        }
    }
}
