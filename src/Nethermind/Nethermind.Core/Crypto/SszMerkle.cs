// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Core.Crypto;

/// <summary>The hash function of an SSZ composite type's Merkleization, the <c>hash</c> keyword of EIP-8526.</summary>
public interface ISszMerkleHasher
{
    /// <summary>Hashes the 64-byte concatenation of two sibling nodes into <paramref name="parent"/>.</summary>
    static abstract void HashPair(ReadOnlySpan<byte> pair, Span<byte> parent);
}

/// <summary>EIP-8526 <c>hash=keccak256</c>: Keccak-256, not the SHA3-256 of FIPS 202.</summary>
public readonly struct Keccak256MerkleHasher : ISszMerkleHasher
{
    public static void HashPair(ReadOnlySpan<byte> pair, Span<byte> parent) => KeccakHash.ComputeHashBytesToSpan(pair, parent);
}

/// <summary>SSZ Merkleization helpers over the hash function <typeparamref name="THasher"/>.</summary>
/// <remarks>
/// EIP-8526 keeps the Merkle tree shape and generalized indices of every type and swaps only the hash function, so
/// one implementation serves every hash; it is cross-checked against the SHA-256 <c>Merkle</c> of
/// <c>Nethermind.Serialization.Ssz</c>. Covers the subset a transaction identity needs: <c>merkleize</c> with a limit,
/// the EIP-7916 progressive Merkleization, and the length and selector mix-ins.
/// </remarks>
public static class SszMerkle<THasher> where THasher : struct, ISszMerkleHasher
{
    private const int MaxDepth = 64;

    /// <summary>The zero-subtree roots by depth, <c>ZeroHashes[i + 1] = hash(ZeroHashes[i], ZeroHashes[i])</c>.</summary>
    private static readonly ValueHash256[] ZeroHashes = BuildZeroHashes();

    private static ValueHash256[] BuildZeroHashes()
    {
        ValueHash256[] hashes = new ValueHash256[MaxDepth + 1];
        for (int i = 1; i < hashes.Length; i++)
        {
            hashes[i] = Hash(in hashes[i - 1], in hashes[i - 1]);
        }

        return hashes;
    }

    /// <summary>SSZ <c>hash(a, b)</c> of two 32-byte nodes.</summary>
    [SkipLocalsInit]
    public static ValueHash256 Hash(in ValueHash256 left, in ValueHash256 right)
    {
        NodePair pair;
        pair.Left = left;
        pair.Right = right;
        Unsafe.SkipInit(out ValueHash256 parent);
        THasher.HashPair(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref pair, 1)), parent.BytesAsSpan);
        return parent;
    }

    /// <summary>Two sibling nodes side by side, the 64-byte block the hasher reads in place.</summary>
    private struct NodePair
    {
        public ValueHash256 Left;
        public ValueHash256 Right;
    }

    /// <summary>SSZ <c>merkleize(chunks, limit)</c>; a zero <paramref name="limit"/> pads to the chunk count.</summary>
    public static ValueHash256 Merkleize(ReadOnlySpan<ValueHash256> chunks, ulong limit = 0)
    {
        ulong width = limit == 0 ? (ulong)chunks.Length : limit;
        ArgumentOutOfRangeException.ThrowIfGreaterThan((ulong)chunks.Length, width, nameof(chunks));
        if (width <= 1)
        {
            return chunks.Length == 1 ? chunks[0] : default;
        }

        int depth = 64 - System.Numerics.BitOperations.LeadingZeroCount(width - 1);
        if (chunks.Length == 0)
        {
            return ZeroHashes[depth];
        }

        ValueHash256[] rented = ArrayPool<ValueHash256>.Shared.Rent(chunks.Length);
        Span<ValueHash256> nodes = rented.AsSpan(0, chunks.Length);
        chunks.CopyTo(nodes);
        int count = nodes.Length;
        for (int level = 0; level < depth; level++)
        {
            int parents = (count + 1) / 2;
            for (int i = 0; i < parents; i++)
            {
                int left = 2 * i;
                nodes[i] = left + 1 < count
                    ? Hash(in nodes[left], in nodes[left + 1])
                    : Hash(in nodes[left], in ZeroHashes[level]);
            }

            count = parents;
        }

        ValueHash256 root = nodes[0];
        ArrayPool<ValueHash256>.Shared.Return(rented);
        return root;
    }

    /// <summary>EIP-7916 <c>merkleize_progressive(chunks, num_leaves)</c>.</summary>
    public static ValueHash256 MerkleizeProgressive(ReadOnlySpan<ValueHash256> chunks, ulong numLeaves = 1)
    {
        if (chunks.IsEmpty)
        {
            return default;
        }

        int split = (int)Math.Min((ulong)chunks.Length, numLeaves);
        ValueHash256 left = Merkleize(chunks[..split], numLeaves);
        ValueHash256 right = MerkleizeProgressive(chunks[split..], checked(numLeaves * 4));
        return Hash(in left, in right);
    }

    /// <summary>The EIP-7916 progressive Merkleization of <paramref name="bytes"/> packed into zero-padded chunks:
    /// the data root of a <c>ProgressiveByteList</c>, before its length is mixed in.</summary>
    public static ValueHash256 MerkleizeProgressive(ReadOnlySpan<byte> bytes)
    {
        int chunkCount = (bytes.Length + 31) / 32;
        ValueHash256[] rented = ArrayPool<ValueHash256>.Shared.Rent(chunkCount);
        Span<ValueHash256> chunks = rented.AsSpan(0, chunkCount);
        chunks.Clear();
        bytes.CopyTo(MemoryMarshal.AsBytes(chunks));
        ValueHash256 root = MerkleizeProgressive(chunks);
        ArrayPool<ValueHash256>.Shared.Return(rented);
        return root;
    }

    /// <summary>SSZ <c>mix_in_length(root, length)</c>.</summary>
    public static ValueHash256 MixInLength(in ValueHash256 root, ulong length) => Hash(in root, Uint64Chunk(length));

    /// <summary>SSZ <c>mix_in_selector(root, selector)</c> of a <c>Union</c>.</summary>
    public static ValueHash256 MixInSelector(in ValueHash256 root, byte selector) => Hash(in root, Uint64Chunk(selector));

    /// <summary>The chunk of an SSZ <c>uint64</c>, or a narrower unsigned integer: little-endian, zero-padded.</summary>
    public static ValueHash256 Uint64Chunk(ulong value)
    {
        ValueHash256 chunk = default;
        BinaryPrimitives.WriteUInt64LittleEndian(chunk.BytesAsSpan, value);
        return chunk;
    }

    /// <summary>The chunk of an SSZ <c>ByteVector[N]</c> for <c>N &lt;= 32</c>: the bytes, zero-padded on the right.</summary>
    public static ValueHash256 BytesChunk(ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bytes.Length, 32, nameof(bytes));
        ValueHash256 chunk = default;
        bytes.CopyTo(chunk.BytesAsSpan);
        return chunk;
    }
}
