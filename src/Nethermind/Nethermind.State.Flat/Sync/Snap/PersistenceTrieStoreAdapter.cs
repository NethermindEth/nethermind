// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// Trie store adapter that writes trie nodes to IPersistence.IWriteBatch; flat account leaves are the caller's responsibility.
/// Uses IPersistenceReader for IsPersisted queries during snap sync.
/// </summary>
internal sealed class PersistenceTrieStoreAdapter(
    IPersistence.IPersistenceReader reader,
    IPersistence.IWriteBatch writeBatch,
    bool enableDoubleWriteCheck) : AbstractMinimalTrieStore
{
    private readonly BasePersistence.IOwnedTrieRlpReader? _ownedReader = UnwrapOwnedReader(reader);

    public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

    public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
        _ownedReader is not null
            ? _ownedReader.TryLoadStateRlpOwned(in path, in hash.ValueHash256, flags)
            : TryLoadRlpFallback(in path, hash, flags);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[]? TryLoadRlpFallback(in TreePath path, Hash256 hash, ReadFlags flags)
    {
        byte[]? rlp = null;
        reader.TryLoadStateRlp(path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    internal static BasePersistence.IOwnedTrieRlpReader? UnwrapOwnedReader(IPersistence.IPersistenceReader current)
    {
        while (true)
        {
            if (current is BasePersistence.IOwnedTrieRlpReader owned) return owned.UnwrapOwnedTrieReader();
            if (current is RefCountingPersistenceReader refCounting)
            {
                current = refCounting.InnerReader;
                continue;
            }
            if (current is CarryForwardCachingPersistence.CachingReader caching)
            {
                current = caching.InnerReader;
                continue;
            }
            return null;
        }
    }

    public override ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
        new StateCommitter(writeBatch, reader, enableDoubleWriteCheck);

    private sealed class StateCommitter(IPersistence.IWriteBatch writeBatch, IPersistence.IPersistenceReader reader, bool enableDoubleWriteCheck) : ICommitter
    {
        public TrieNode CommitNode(ref TreePath path, TrieNode node)
        {
            if (enableDoubleWriteCheck && reader.TryLoadStateRlp(path, ReadFlags.None, static (_, _) => { }, 0))
            {
                throw new InvalidOperationException($"Double state rlp write. {path}");
            }
            writeBatch.SetStateTrieNode(path, node.FullRlp.AsSpan());
            return node;
        }

        public void Dispose() { }
    }
}

/// <summary>
/// Storage trie store adapter that writes trie nodes to IPersistence.IWriteBatch; flat storage leaves are the caller's responsibility.
/// Uses IPersistenceReader for IsPersisted queries during snap sync.
/// </summary>
internal sealed class PersistenceStorageTrieStoreAdapter(
    IPersistence.IPersistenceReader reader,
    IPersistence.IWriteBatch writeBatch,
    Hash256 addressHash,
    bool enableDoubleWriteCheck) : AbstractMinimalTrieStore
{
    public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

    public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
    {
        byte[]? rlp = null;
        reader.TryLoadStorageRlp(addressHash.ValueHash256, path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    public override ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
        new StorageCommitter(writeBatch, reader, addressHash, enableDoubleWriteCheck);

    private sealed class StorageCommitter(IPersistence.IWriteBatch writeBatch, IPersistence.IPersistenceReader reader, Hash256 address, bool enableDoubleWriteCheck) : ICommitter
    {
        public TrieNode CommitNode(ref TreePath path, TrieNode node)
        {
            if (enableDoubleWriteCheck && reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (_, _) => { }, 0))
            {
                throw new InvalidOperationException($"Double storage rlp write. {address} {path}");
            }
            writeBatch.SetStorageTrieNode(address, path, node.FullRlp.AsSpan());
            return node;
        }

        public void Dispose() { }
    }
}

/// <summary>
/// Thread-local storage trie store adapter that reads persisted nodes from <see cref="IPersistence.IPersistenceReader"/>
/// and stages committed nodes into <paramref name="stagedNodes"/> for single-threaded replay onto an <see cref="IPersistence.IWriteBatch"/>.
/// </summary>
internal sealed class StagingStorageTrieStoreAdapter(
    IPersistence.IPersistenceReader reader,
    BasePersistence.IOwnedTrieRlpReader? ownedReader,
    in ValueHash256 addressHash,
    ArrayPoolList<(TreePath Path, CappedArray<byte> Rlp)> stagedNodes) : AbstractMinimalTrieStore
{
    private readonly ValueHash256 _addressHash = addressHash;

    public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

    public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
        ownedReader is not null
            ? ownedReader.TryLoadStorageRlpOwned(in _addressHash, in path, in hash.ValueHash256, flags)
            : TryLoadRlpFallback(in path, hash, flags);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[]? TryLoadRlpFallback(in TreePath path, Hash256 hash, ReadFlags flags)
    {
        byte[]? rlp = null;
        reader.TryLoadStorageRlp(in _addressHash, in path, in hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
        return rlp;
    }

    public override ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
        new StagingCommitter(stagedNodes);

    private sealed class StagingCommitter(ArrayPoolList<(TreePath Path, CappedArray<byte> Rlp)> stagedNodes) : ICommitter
    {
        public TrieNode CommitNode(ref TreePath path, TrieNode node)
        {
            stagedNodes.Add((path, node.FullRlp));
            return node;
        }

        public void Dispose() { }
    }
}
