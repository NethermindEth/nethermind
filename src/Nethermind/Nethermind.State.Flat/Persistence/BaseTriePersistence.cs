// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Common persistence logic for Trie. The trie is encoded with 4 different database columns. This implementation
/// exploits the fact that a vast majority of the key's TreePath have a length less than 15, which can be encoded
/// with only 8 bytes. The average length of the TreePath only increases by 1 if the number of keys increases by 16x.
///
/// To handle cases where path length is greater than 15, a separate fallback column is used which stores both state
/// and storage nodes, with a prefix partition key (0x00 or 0x01) to separate them.
///
/// For storage, only 20 bytes of the hashed address are used. The first 4 bytes are placed in front while the
/// remaining 16 bytes are placed at the end. This makes RocksDB's index smaller due to index key shortening.
///
/// <code>
/// === Main Columns (optimized for short paths) ===
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ StateNodesTop (path length 0-5)                                                          Total: 3 bytes    │
/// ├──────────────┬──────────────┬──────────────────────────────────────────────────────────────────────────────┤
/// │ Byte 0       │ Byte 1       │ Byte 2                                                                       │
/// │ Path[0]      │ Path[1]      │ Path[2] upper 4 bits | Length lower 4 bits                                   │
/// └──────────────┴──────────────┴──────────────────────────────────────────────────────────────────────────────┘
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ StateNodes (path length 6-15)                                                            Total: 8 bytes    │
/// ├────────────────────────────────────────┬────────────────────────────────────────────────────────────────────┤
/// │ Bytes 0-6                              │ Byte 7                                                             │
/// │ Path[0..7]                             │ Path[7] upper 4 bits | Length lower 4 bits                         │
/// └────────────────────────────────────────┴────────────────────────────────────────────────────────────────────┘
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ StorageNodes (path length 0-15)                                                          Total: 28 bytes   │
/// ├──────────────────────────┬───────────────────────────────────┬──────────────────────────────────────────────┤
/// │ Bytes 0-3                │ Bytes 4-11                        │ Bytes 12-27                                  │
/// │ Address[0..4]            │ Path via EncodeWith8Byte          │ Address[4..20]                               │
/// └──────────────────────────┴───────────────────────────────────┴──────────────────────────────────────────────┘
///
/// === FallbackNodes Column (for long paths, prefix-partitioned) ===
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ State nodes (path length 16+)                                                            Total: 34 bytes   │
/// ├──────────────┬──────────────────────────────────────────────────────────────────┬───────────────────────────┤
/// │ Byte 0       │ Bytes 1-32                                                       │ Byte 33                   │
/// │ 0x00         │ Full 32-byte path                                                │ Path length               │
/// └──────────────┴──────────────────────────────────────────────────────────────────┴───────────────────────────┘
///
/// ┌─────────────────────────────────────────────────────────────────────────────────────────────────────────────┐
/// │ Storage nodes (path length 16+)                                                          Total: 54 bytes   │
/// ├────────┬────────────────┬─────────────────────────────────┬─────────────┬───────────────────────────────────┤
/// │ Byte 0 │ Bytes 1-4      │ Bytes 5-36                      │ Byte 37     │ Bytes 38-53                       │
/// │ 0x01   │ Address[0..4]  │ Full 32-byte path               │ Path length │ Address[4..20]                    │
/// └────────┴────────────────┴─────────────────────────────────┴─────────────┴───────────────────────────────────┘
/// </code>
/// </summary>
public static class BaseTriePersistence
{
    private const int StorageHashPrefixLength = 20; // Store prefix of the 32 byte of the storage. Reduces index size.
    internal const byte StateFallbackPrefix = 0;
    internal const byte StorageFallbackPrefix = 1;
    private const int FullPathLength = 32;
    private const int PathLengthLength = 1;

    private const int ShortenedPathThreshold = 15; // Must be odd
    internal const int ShortenedPathLength = 8; // ceil of ShortenedPathThreshold/2

    // Note to self: Splitting the storage tree have been shown to not improve block cache hit rate
    private const int StateNodesTopThreshold = 5;
    internal const int StateNodesTopPathLength = 3;

    internal const int FullStateNodesKeyLength = 1 + FullPathLength + PathLengthLength;

    private const int StoragePrefixPortion = BasePersistence.StoragePrefixPortion;
    internal const int ShortenedStorageNodesKeyLength = StoragePrefixPortion + ShortenedPathLength + (StorageHashPrefixLength - StoragePrefixPortion);
    internal const int FullStorageNodesKeyLength = 1 + StorageHashPrefixLength + FullPathLength + PathLengthLength;
    internal const int ColocatedStorageNodeKeyLength = StorageHashPrefixLength + FullPathLength + PathLengthLength;
    internal const int ColocatedStateNodeKeyLength = FullPathLength + PathLengthLength;

    /// <summary>The trie column a node key of <paramref name="keyLength"/> bytes belongs to; the column key layouts have distinct lengths.</summary>
    internal static FlatDbColumns ColumnOfNodeKey(int keyLength) => keyLength switch
    {
        StateNodesTopPathLength => FlatDbColumns.StateTopNodes,
        ShortenedPathLength => FlatDbColumns.StateNodes,
        ShortenedStorageNodesKeyLength => FlatDbColumns.StorageNodes,
        _ => FlatDbColumns.FallbackNodes,
    };

    private static ReadOnlySpan<byte> EncodeStateTopNodeKey(Span<byte> buffer, in TreePath path)
    {
        path.EncodeWith3Byte(buffer);
        return buffer[..StateNodesTopPathLength];
    }

    private static ReadOnlySpan<byte> EncodeShortenedStateNodeKey(Span<byte> buffer, in TreePath path)
    {
        // Looks like this <8-byte-path>
        // Last 4 bit of the path is the length

        path.EncodeWith8Byte(buffer);
        return buffer[..ShortenedPathLength];
    }

    private static ReadOnlySpan<byte> EncodeFullStateNodeKey(Span<byte> buffer, in TreePath path)
    {
        // Looks like this <0-constant><32-byte-path><1-byte-length>
        buffer[0] = StateFallbackPrefix;
        path.Path.Bytes.CopyTo(buffer[1..]);
        buffer[(1 + FullPathLength)] = (byte)path.Length;
        return buffer[..FullStateNodesKeyLength];
    }

    internal static ReadOnlySpan<byte> EncodeShortenedStorageNodeKey(Span<byte> buffer, in ValueHash256 addr, in TreePath path)
    {
        // Looks like this <4-byte-address-prefix><8-byte-path-portion><16-byte-remaining-address>
        addr.Bytes[..StoragePrefixPortion].CopyTo(buffer);
        path.EncodeWith8Byte(buffer[StoragePrefixPortion..]);
        addr.Bytes[StoragePrefixPortion..StorageHashPrefixLength].CopyTo(buffer[(StoragePrefixPortion + ShortenedPathLength)..]);
        return buffer[..ShortenedStorageNodesKeyLength];
    }

    /// <summary>A state node key in the flat Account column: the zero-padded path sorts the node just before the accounts it covers.</summary>
    internal static ReadOnlySpan<byte> EncodeColocatedStateNodeKey(Span<byte> buffer, in TreePath path)
    {
        // Looks like this <32-byte-path><1-byte-length>
        path.Path.Bytes.CopyTo(buffer);
        buffer[FullPathLength] = (byte)path.Length;
        return buffer[..ColocatedStateNodeKeyLength];
    }

    /// <summary>A storage node key in the flat Storage column: the zero-padded path sorts the node just before the slots it covers.</summary>
    internal static ReadOnlySpan<byte> EncodeColocatedStorageNodeKey(Span<byte> buffer, scoped ReadOnlySpan<byte> address, in TreePath path)
    {
        // Looks like this <20-byte-address><32-byte-path><1-byte-length>
        address[..StorageHashPrefixLength].CopyTo(buffer);
        path.Path.Bytes.CopyTo(buffer[StorageHashPrefixLength..]);
        buffer[StorageHashPrefixLength + FullPathLength] = (byte)path.Length;
        return buffer[..ColocatedStorageNodeKeyLength];
    }

    private static ReadOnlySpan<byte> EncodeFullStorageNodeKey(Span<byte> buffer, in ValueHash256 address, in TreePath path)
    {
        // Looks like this <1-constant><4-byte-address-prefix><32-byte-path><1-byte-length><16-byte-remaining-address>
        buffer[0] = StorageFallbackPrefix;
        address.Bytes[..StoragePrefixPortion].CopyTo(buffer[1..]);
        path.Path.Bytes.CopyTo(buffer[(1 + StoragePrefixPortion)..]);
        buffer[(1 + StoragePrefixPortion + FullPathLength)] = (byte)path.Length;
        address.Bytes[StoragePrefixPortion..StorageHashPrefixLength].CopyTo(buffer[(1 + StoragePrefixPortion + FullPathLength + PathLengthLength)..]);
        return buffer[..FullStorageNodesKeyLength];
    }

    /// <param name="elideStorageLeaves">Storage leaves are not written; a node stored at a leaf's path is deleted.</param>
    /// <param name="elideStateLeaves">State leaves are written as their <see cref="StateLeafElision"/> stubs.</param>
    /// <param name="nodesOutsideSnapshot">Nodes may be stored where the snapshots do not show them, as in the trie node log, so a
    /// node at an elided leaf's path is deleted without checking that it is stored.</param>
    public readonly struct WriteBatch(
        ISortedKeyValueStore stateTopNodesSnap,
        ISortedKeyValueStore stateNodesSnap,
        ISortedKeyValueStore storageNodesSnap,
        ISortedKeyValueStore fallbackNodesSnap,
        IWriteBatch stateTopNodes,
        IWriteBatch stateNodes,
        IWriteBatch storageNodes,
        IWriteBatch fallbackNodes,
        WriteFlags flags,
        bool elideStorageLeaves = false,
        bool elideStateLeaves = false,
        bool nodesOutsideSnapshot = false,
        bool colocatedStorageNodes = false,
        bool colocatedStateNodes = false
    ) : BasePersistence.ITrieWriteBatch
    {
        [SkipLocalsInit]
        public void SelfDestruct(in ValueHash256 accountPath)
        {
            if (colocatedStorageNodes)
            {
                Span<byte> first = stackalloc byte[StorageHashPrefixLength];
                Span<byte> last = stackalloc byte[ColocatedStorageNodeKeyLength + 1];
                BasePersistence.CreateStorageRange(accountPath.Bytes, first, last, StorageHashPrefixLength);
                BasePersistence.DeleteMatchingKeys(storageNodesSnap, storageNodes, first, last, ColocatedStorageNodeKeyLength, flags);
                return;
            }

            ReadOnlySpan<byte> addressSuffix = accountPath.Bytes[StoragePrefixPortion..StorageHashPrefixLength];

            Span<byte> firstKey = stackalloc byte[1 + StoragePrefixPortion];
            Span<byte> lastKey = stackalloc byte[FullStorageNodesKeyLength + 1];

            // Technically, this is kinda not needed for nodes as it's always traversed so orphaned trie just get skipped.
            // Delete from StorageNodes
            BasePersistence.CreateStorageRange(accountPath.Bytes, firstKey[..StoragePrefixPortion], lastKey[..(ShortenedStorageNodesKeyLength + 1)], StoragePrefixPortion);
            BasePersistence.DeleteMatchingKeys(storageNodesSnap, storageNodes,
                firstKey[..StoragePrefixPortion], lastKey[..(ShortenedStorageNodesKeyLength + 1)],
                StoragePrefixPortion + ShortenedPathLength, addressSuffix, flags);

            // Delete from FallbackNodes (prefix 0x01)
            firstKey[0] = 1;
            lastKey[0] = 1;
            BasePersistence.CreateStorageRange(accountPath.Bytes, firstKey[1..], lastKey[1..], StoragePrefixPortion);
            BasePersistence.DeleteMatchingKeys(fallbackNodesSnap, fallbackNodes, firstKey, lastKey,
                1 + StoragePrefixPortion + FullPathLength + PathLengthLength, addressSuffix, flags);
        }

        [SkipLocalsInit]
        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount)
        {
            ReadOnlySpan<byte> fromAccount = fromPath.Bytes[..StorageHashPrefixLength];
            ReadOnlySpan<byte> toAccount = toPath.Bytes[..StorageHashPrefixLength];
            ReadOnlySpan<byte> kept = keptAccount is { } keptPath ? keptPath.Bytes[..StorageHashPrefixLength] : default;

            Span<byte> firstKey = stackalloc byte[1 + StoragePrefixPortion];
            Span<byte> lastKey = stackalloc byte[FullStorageNodesKeyLength + 1];

            if (colocatedStorageNodes)
            {
                lastKey.Fill(0xff);
                toAccount.CopyTo(lastKey);
                BasePersistence.DeleteKeysOfAccountRange(storageNodesSnap, storageNodes, fromAccount, lastKey[..(ColocatedStorageNodeKeyLength + 1)],
                    ColocatedStorageNodeKeyLength, prefixOffset: 0, StorageHashPrefixLength, suffixOffset: StorageHashPrefixLength, fromAccount, toAccount, kept, flags);
                return;
            }

            // StorageNodes
            lastKey.Fill(0xff);
            toPath.Bytes[..StoragePrefixPortion].CopyTo(lastKey);
            BasePersistence.DeleteKeysOfAccountRange(storageNodesSnap, storageNodes,
                fromPath.Bytes[..StoragePrefixPortion], lastKey[..(ShortenedStorageNodesKeyLength + 1)],
                ShortenedStorageNodesKeyLength, prefixOffset: 0, StoragePrefixPortion,
                suffixOffset: StoragePrefixPortion + ShortenedPathLength, fromAccount, toAccount, kept, flags);

            // FallbackNodes (prefix 0x01)
            firstKey[0] = 1;
            fromPath.Bytes[..StoragePrefixPortion].CopyTo(firstKey[1..]);
            lastKey.Fill(0xff);
            lastKey[0] = 1;
            toPath.Bytes[..StoragePrefixPortion].CopyTo(lastKey[1..]);
            BasePersistence.DeleteKeysOfAccountRange(fallbackNodesSnap, fallbackNodes, firstKey, lastKey,
                FullStorageNodesKeyLength, prefixOffset: 1, StoragePrefixPortion,
                suffixOffset: 1 + StoragePrefixPortion + FullPathLength + PathLengthLength, fromAccount, toAccount, kept, flags);
        }

        [SkipLocalsInit]
        public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp)
        {
            if (elideStateLeaves && LeafRlp.IsLeaf(rlp))
            {
                Span<byte> stub = stackalloc byte[StateLeafElision.StubLength];
                StateLeafElision.WriteStub(path, rlp, stub);
                rlp = stub;
            }

            switch (path.Length)
            {
                case <= StateNodesTopThreshold:
                    stateTopNodes.PutSpan(EncodeStateTopNodeKey(stackalloc byte[StateNodesTopPathLength], path), rlp, flags);
                    break;
                case var _ when colocatedStateNodes:
                    stateNodes.PutSpan(EncodeColocatedStateNodeKey(stackalloc byte[ColocatedStateNodeKeyLength], path), rlp, flags);
                    break;
                case <= ShortenedPathThreshold:
                    stateNodes.PutSpan(EncodeShortenedStateNodeKey(stackalloc byte[ShortenedPathLength], path), rlp, flags);
                    break;
                default:
                    fallbackNodes.PutSpan(EncodeFullStateNodeKey(stackalloc byte[FullStateNodesKeyLength], in path), rlp, flags);
                    break;
            }
        }

        [SkipLocalsInit]
        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp)
        {
            // Ordered block batches can skip absent keys. Concurrent sync batches can write after the snapshot.
            if (elideStorageLeaves && LeafRlp.IsRebuildableStorageLeaf(rlp))
            {
                DeleteStorageTrieNodeIfStored(address, path);
                return;
            }

            if (colocatedStorageNodes)
            {
                storageNodes.PutSpan(EncodeColocatedStorageNodeKey(stackalloc byte[ColocatedStorageNodeKeyLength], address.Bytes, path), rlp, flags);
                return;
            }

            switch (path.Length)
            {
                case <= ShortenedPathThreshold:
                    storageNodes.PutSpan(EncodeShortenedStorageNodeKey(stackalloc byte[ShortenedStorageNodesKeyLength], address, path), rlp, flags);
                    break;
                default:
                    fallbackNodes.PutSpan(EncodeFullStorageNodeKey(stackalloc byte[FullStorageNodesKeyLength], address, in path), rlp, flags);
                    break;
            }
        }

        [SkipLocalsInit]
        private void DeleteStorageTrieNodeIfStored(in ValueHash256 address, in TreePath path)
        {
            if (colocatedStorageNodes)
            {
                ReadOnlySpan<byte> key = EncodeColocatedStorageNodeKey(stackalloc byte[ColocatedStorageNodeKeyLength], address.Bytes, path);
                if (nodesOutsideSnapshot || storageNodesSnap.KeyExists(key)) storageNodes.Set(key, null, flags);
            }
            else if (path.Length <= ShortenedPathThreshold)
            {
                ReadOnlySpan<byte> key = EncodeShortenedStorageNodeKey(stackalloc byte[ShortenedStorageNodesKeyLength], address, path);
                if (nodesOutsideSnapshot || storageNodesSnap.KeyExists(key)) storageNodes.Set(key, null, flags);
            }
            else
            {
                ReadOnlySpan<byte> key = EncodeFullStorageNodeKey(stackalloc byte[FullStorageNodesKeyLength], address, in path);
                if (nodesOutsideSnapshot || fallbackNodesSnap.KeyExists(key)) fallbackNodes.Set(key, null, flags);
            }
        }

        /// <inheritdoc cref="IPersistence.IWriteBatch.DeleteStateTrieNode"/>
        [SkipLocalsInit]
        public void DeleteStateTrieNode(in TreePath path)
        {
            switch (path.Length)
            {
                case <= StateNodesTopThreshold:
                    stateTopNodes.Set(EncodeStateTopNodeKey(stackalloc byte[StateNodesTopPathLength], path), null, flags);
                    break;
                case var _ when colocatedStateNodes:
                    stateNodes.Set(EncodeColocatedStateNodeKey(stackalloc byte[ColocatedStateNodeKeyLength], path), null, flags);
                    break;
                case <= ShortenedPathThreshold:
                    stateNodes.Set(EncodeShortenedStateNodeKey(stackalloc byte[ShortenedPathLength], path), null, flags);
                    break;
                default:
                    fallbackNodes.Set(EncodeFullStateNodeKey(stackalloc byte[FullStateNodesKeyLength], in path), null, flags);
                    break;
            }
        }

        /// <inheritdoc cref="IPersistence.IWriteBatch.DeleteStorageTrieNode"/>
        [SkipLocalsInit]
        public void DeleteStorageTrieNode(in ValueHash256 address, in TreePath path)
        {
            if (colocatedStorageNodes)
            {
                storageNodes.Set(EncodeColocatedStorageNodeKey(stackalloc byte[ColocatedStorageNodeKeyLength], address.Bytes, path), null, flags);
                return;
            }

            switch (path.Length)
            {
                case <= ShortenedPathThreshold:
                    storageNodes.Set(EncodeShortenedStorageNodeKey(stackalloc byte[ShortenedStorageNodesKeyLength], address, path), null, flags);
                    break;
                default:
                    fallbackNodes.Set(EncodeFullStorageNodeKey(stackalloc byte[FullStorageNodesKeyLength], address, in path), null, flags);
                    break;
            }
        }

        /// <inheritdoc cref="IPersistence.IWriteBatch.DeleteStateTrieNodeRange"/>
        [SkipLocalsInit]
        public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to)
        {
            // State trie nodes are stored across 3 columns based on path length:
            // - StateNodesTop: path length 0-5 (3 byte keys)
            // - StateNodes: path length 6-15 (8 byte keys)
            // - FallbackNodes: path length 16+ (34 byte keys with 0x00 prefix)
            // Each column is scanned over the [from, to] value range and a node is removed only when its whole
            // subtree [ToLowerBoundPath, ToUpperBoundPath] is contained in [from, to] (see IsFullyContained).

            Span<byte> firstKeyBuf = stackalloc byte[FullStateNodesKeyLength];
            Span<byte> lastKeyBuf = stackalloc byte[FullStateNodesKeyLength + 1];

            EncodeStateTopNodeKey(firstKeyBuf[..StateNodesTopPathLength], new TreePath(from, 0));
            EncodeStateTopNodeKey(lastKeyBuf[..StateNodesTopPathLength], new TreePath(to, StateNodesTopThreshold));
            lastKeyBuf[StateNodesTopPathLength] = 0;
            DeleteContainedKeys(stateTopNodesSnap, stateTopNodes,
                firstKeyBuf[..StateNodesTopPathLength], lastKeyBuf[..(StateNodesTopPathLength + 1)],
                StateNodesTopPathLength, pathOffset: 0, pathBytes: StateNodesTopPathLength, packedLength: true, from, to, flags);

            if (colocatedStateNodes)
            {
                EncodeColocatedStateNodeKey(firstKeyBuf, new TreePath(from, 0));
                EncodeColocatedStateNodeKey(lastKeyBuf, new TreePath(to, 2 * FullPathLength));
                lastKeyBuf[ColocatedStateNodeKeyLength] = 0;
                DeleteContainedKeys(stateNodesSnap, stateNodes,
                    firstKeyBuf[..ColocatedStateNodeKeyLength], lastKeyBuf[..(ColocatedStateNodeKeyLength + 1)],
                    ColocatedStateNodeKeyLength, pathOffset: 0, pathBytes: FullPathLength, packedLength: false, from, to, flags);
                return;
            }

            EncodeShortenedStateNodeKey(firstKeyBuf[..ShortenedPathLength], new TreePath(from, 0));
            EncodeShortenedStateNodeKey(lastKeyBuf[..ShortenedPathLength], new TreePath(to, ShortenedPathThreshold));
            lastKeyBuf[ShortenedPathLength] = 0;
            DeleteContainedKeys(stateNodesSnap, stateNodes,
                firstKeyBuf[..ShortenedPathLength], lastKeyBuf[..(ShortenedPathLength + 1)],
                ShortenedPathLength, pathOffset: 0, pathBytes: ShortenedPathLength, packedLength: true, from, to, flags);

            EncodeFullStateNodeKey(firstKeyBuf, new TreePath(from, 0));
            EncodeFullStateNodeKey(lastKeyBuf[..FullStateNodesKeyLength], new TreePath(to, 2 * FullPathLength));
            lastKeyBuf[FullStateNodesKeyLength] = 0;
            DeleteContainedKeys(fallbackNodesSnap, fallbackNodes,
                firstKeyBuf, lastKeyBuf[..(FullStateNodesKeyLength + 1)],
                FullStateNodesKeyLength, pathOffset: 1, pathBytes: FullPathLength, packedLength: false, from, to, flags);
        }

        /// <inheritdoc cref="IPersistence.IWriteBatch.DeleteStorageTrieNodeRange(in ValueHash256, in ValueHash256, in ValueHash256)"/>
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) =>
            ScanStorageTrieNodeRange(addressHash, from, to, delete: true, beforeDelete: null);

        /// <inheritdoc cref="IPersistence.IWriteBatch.DeleteStorageTrieNodeRange(in ValueHash256, in ValueHash256, in ValueHash256, Action?)"/>
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete) =>
            ScanStorageTrieNodeRange(addressHash, from, to, delete: true, beforeDelete);

        /// <inheritdoc cref="BasePersistence.ITrieWriteBatch.IsStorageTrieNodeRangeEmpty"/>
        public bool IsStorageTrieNodeRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) =>
            !ScanStorageTrieNodeRange(addressHash, from, to, delete: false, beforeDelete: null);

        /// <returns>Whether a node contained in the range was found; a probe stops at the first.</returns>
        [SkipLocalsInit]
        private bool ScanStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, bool delete, Action? beforeDelete)
        {
            // Storage trie nodes are stored across 2 columns based on path length:
            // - StorageNodes: path length 0-15 (28 byte keys)
            // - FallbackNodes: path length 16+ (54 byte keys with 0x01 prefix)
            ReadOnlySpan<byte> addressSuffix = addressHash.Bytes[StoragePrefixPortion..StorageHashPrefixLength];

            Span<byte> firstKeyBuf = stackalloc byte[FullStorageNodesKeyLength];
            Span<byte> lastKeyBuf = stackalloc byte[FullStorageNodesKeyLength + 1];

            if (colocatedStorageNodes)
            {
                EncodeColocatedStorageNodeKey(firstKeyBuf, addressHash.Bytes, new TreePath(from, 0));
                EncodeColocatedStorageNodeKey(lastKeyBuf, addressHash.Bytes, new TreePath(to, 2 * FullPathLength));
                lastKeyBuf[ColocatedStorageNodeKeyLength] = 0;
                return DeleteContainedKeys(storageNodesSnap, delete ? storageNodes : null,
                    firstKeyBuf[..ColocatedStorageNodeKeyLength], lastKeyBuf[..(ColocatedStorageNodeKeyLength + 1)],
                    ColocatedStorageNodeKeyLength, pathOffset: StorageHashPrefixLength, pathBytes: FullPathLength, packedLength: false,
                    from, to, flags, beforeDelete: beforeDelete);
            }

            EncodeShortenedStorageNodeKey(firstKeyBuf[..ShortenedStorageNodesKeyLength], addressHash, new TreePath(from, 0));
            EncodeShortenedStorageNodeKey(lastKeyBuf[..ShortenedStorageNodesKeyLength], addressHash, new TreePath(to, ShortenedPathThreshold));
            lastKeyBuf[ShortenedStorageNodesKeyLength] = 0;
            bool found = DeleteContainedKeys(storageNodesSnap, delete ? storageNodes : null,
                firstKeyBuf[..ShortenedStorageNodesKeyLength], lastKeyBuf[..(ShortenedStorageNodesKeyLength + 1)],
                ShortenedStorageNodesKeyLength, pathOffset: StoragePrefixPortion, pathBytes: ShortenedPathLength, packedLength: true,
                from, to, flags, suffixOffset: StoragePrefixPortion + ShortenedPathLength, addressSuffix, beforeDelete);
            if (found && !delete) return true;
            if (found) beforeDelete = null;

            EncodeFullStorageNodeKey(firstKeyBuf, addressHash, new TreePath(from, 0));
            EncodeFullStorageNodeKey(lastKeyBuf[..FullStorageNodesKeyLength], addressHash, new TreePath(to, 2 * FullPathLength));
            lastKeyBuf[FullStorageNodesKeyLength] = 0;
            bool foundLong = DeleteContainedKeys(fallbackNodesSnap, delete ? fallbackNodes : null,
                firstKeyBuf, lastKeyBuf[..(FullStorageNodesKeyLength + 1)],
                FullStorageNodesKeyLength, pathOffset: 1 + StoragePrefixPortion, pathBytes: FullPathLength, packedLength: false,
                from, to, flags, suffixOffset: 1 + StoragePrefixPortion + FullPathLength + PathLengthLength, addressSuffix, beforeDelete);
            return found || foundLong;
        }
    }

    /// <summary>
    /// Scans <c>[firstKey, lastKey)</c> and removes every key whose node is entirely contained in <c>[from, to]</c>.
    /// The node's path value and length are decoded from the key (<paramref name="pathOffset"/>/<paramref name="pathBytes"/>,
    /// with the length packed in the low nibble of the last path byte when <paramref name="packedLength"/>, else the byte
    /// after the path); for storage columns an optional <paramref name="addressSuffix"/> must match at
    /// <paramref name="suffixOffset"/>.
    /// </summary>
    /// <param name="batch">Where the deletes go; null only probes, stopping at the first contained key.</param>
    /// <returns>Whether a contained key was found.</returns>
    [SkipLocalsInit]
    private static bool DeleteContainedKeys(
        ISortedKeyValueStore snap, IWriteBatch? batch,
        scoped ReadOnlySpan<byte> firstKey, scoped ReadOnlySpan<byte> lastKey,
        int keyLength, int pathOffset, int pathBytes, bool packedLength,
        in ValueHash256 from, in ValueHash256 to, WriteFlags flags,
        int suffixOffset = -1, scoped ReadOnlySpan<byte> addressSuffix = default, Action? beforeDelete = null)
    {
        bool found = false;
        using ISortedView view = snap.GetViewBetween(firstKey, lastKey);
        Span<byte> value = stackalloc byte[FullPathLength];
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) continue;
            if (suffixOffset >= 0 && !key[suffixOffset..].SequenceEqual(addressSuffix)) continue;

            value.Clear();
            key.Slice(pathOffset, pathBytes).CopyTo(value);
            int length;
            if (packedLength)
            {
                length = value[pathBytes - 1] & 0x0f;
                value[pathBytes - 1] &= 0xf0; // the low nibble held the length, not path data
            }
            else
            {
                length = key[pathOffset + pathBytes];
            }

            if (!IsFullyContained(value, length, from, to)) continue;

            found = true;
            if (batch is null) break;

            beforeDelete?.Invoke();
            beforeDelete = null;
            batch.Set(key, null, flags);
        }

        return found;
    }

    /// <summary>Whether the subtree of the node at (<paramref name="value"/>, <paramref name="length"/>) is within <c>[from, to]</c>.</summary>
    private static bool IsFullyContained(scoped ReadOnlySpan<byte> value, int length, in ValueHash256 from, in ValueHash256 to)
    {
        TreePath path = new(new ValueHash256(value), length);
        return from.CompareTo(path.ToLowerBoundPath()) <= 0 && path.ToUpperBoundPath().CompareTo(to) <= 0;
    }

    public readonly struct Reader(
        IReadOnlyKeyValueStore stateTopNodes,
        IReadOnlyKeyValueStore stateNodes,
        IReadOnlyKeyValueStore storageNodes,
        IReadOnlyKeyValueStore fallbackNodes,
        bool colocatedStorageNodes = false,
        bool colocatedStateNodes = false
    ) : BasePersistence.ITrieReader
    {
        public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            path.Length switch
            {
                <= StateNodesTopThreshold => stateTopNodes.TryGet(EncodeStateTopNodeKey(stackalloc byte[StateNodesTopPathLength], in path), flags, action, arg),
                _ when colocatedStateNodes => stateNodes.TryGet(EncodeColocatedStateNodeKey(stackalloc byte[ColocatedStateNodeKeyLength], in path), flags, action, arg),
                <= ShortenedPathThreshold => stateNodes.TryGet(EncodeShortenedStateNodeKey(stackalloc byte[ShortenedPathLength], in path), flags, action, arg),
                _ => fallbackNodes.TryGet(EncodeFullStateNodeKey(stackalloc byte[FullStateNodesKeyLength], in path), flags, action, arg)
            };

        public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
            colocatedStorageNodes
                ? storageNodes.TryGet(EncodeColocatedStorageNodeKey(stackalloc byte[ColocatedStorageNodeKeyLength], address.Bytes, in path), flags, action, arg)
                : path.Length <= ShortenedPathThreshold
                ? storageNodes.TryGet(EncodeShortenedStorageNodeKey(stackalloc byte[ShortenedStorageNodesKeyLength], address, in path), flags, action, arg)
                : fallbackNodes.TryGet(EncodeFullStorageNodeKey(stackalloc byte[FullStorageNodesKeyLength], address, in path), flags, action, arg);
    }
}
