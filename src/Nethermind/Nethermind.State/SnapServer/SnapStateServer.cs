//  Copyright (c) 2021 Demerzel Solutions Limited
//  This file is part of the Nethermind library.
//
//  The Nethermind library is free software: you can redistribute it and/or modify
//  it under the terms of the GNU Lesser General Public License as published by
//  the Free Software Foundation, either version 3 of the License, or
//  (at your option) any later version.
//
//  The Nethermind library is distributed in the hope that it will be useful,
//  but WITHOUT ANY WARRANTY; without even the implied warranty of
//  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
//  GNU Lesser General Public License for more details.
//
//  You should have received a copy of the GNU Lesser General Public License
//  along with the Nethermind. If not, see <http://www.gnu.org/licenses/>.
//

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Snap;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.SnapServer;

public class SnapStateServer : ISnapStateServer
{
    public bool CanServe => true;

    private readonly IReadOnlyTrieStore _store;
    private readonly TrieStoreWithReadFlags _storeWithReadFlag;
    private readonly ILogManager _logManager;
    private readonly ILogger _logger;

    // On flatdb/halfpath, using ReadAhead flag significantly reduce IOPs by reading a larger chunk of sequential data.
    // It also skip the block cache, which reduces impact on block processing.
    // On hashdb, this causes each IOP to be significantly larger, so it make it a lot slower than it already is.
    private readonly ReadFlags _optimizedReadFlags = ReadFlags.HintCacheMiss;

    private readonly AccountDecoder _decoder = new();
    private readonly ILastNStateRootTracker? _lastNStateRootTracker;

    public SnapStateServer(IReadOnlyTrieStore trieStore, ILogManager logManager, ILastNStateRootTracker? lastNStateRootTracker = null)
    {
        _store = trieStore ?? throw new ArgumentNullException(nameof(trieStore));
        _lastNStateRootTracker = lastNStateRootTracker;
        _logManager = logManager ?? throw new ArgumentNullException(nameof(logManager));
        _logger = logManager.GetClassLogger<SnapStateServer>();

        if (_store.Scheme == INodeStorage.KeyScheme.HalfPath)
        {
            _optimizedReadFlags = ReadFlags.HintReadAhead;
        }
        _storeWithReadFlag = new TrieStoreWithReadFlags(_store.GetTrieStore(null), _optimizedReadFlags);
    }

    private bool IsRootMissing(Hash256 stateRoot) => (!_store.HasRoot(stateRoot)) || _lastNStateRootTracker?.HasStateRoot(stateRoot) == false;

    public IByteArrayList? GetTrieNodes(IReadOnlyList<PathGroup> pathSet, Hash256 rootHash, long byteLimit, CancellationToken cancellationToken)
    {
        if (IsRootMissing(rootHash)) return EmptyByteArrayList.Instance;

        if (_logger.IsDebug) _logger.Debug($"Get trie nodes {pathSet.Count}");
        // TODO: use cache to reduce node retrieval from disk
        byteLimit = Math.Max(Math.Min(byteLimit, ISnapStateServer.HardResponseByteLimit), 1);
        int pathLength = pathSet.Count;
        using DeferredRlpItemList.Builder builder = new(pathLength);
        DeferredRlpItemList.Builder.Writer writer = builder.BeginRootContainer();
        StateTree tree = new(_store, _logManager);
        bool abort = false;
        long responseSize = 0;
        int lookups = 0;
        Span<byte> hexPathBuffer = stackalloc byte[2 * (Hash256.Size + 1) + 1];

        for (int i = 0; i < pathLength && !abort && responseSize < byteLimit && lookups < ISnapStateServer.MaxTrieNodeLookups && !cancellationToken.IsCancellationRequested; i++)
        {
            byte[][]? requestedPath = pathSet[i].Group;
            switch (requestedPath.Length)
            {
                case 0:
                    return null;
                case 1:
                    try
                    {
                        // A path no node can sit at is answered like a missing node: with an empty slot.
                        byte[]? rlp = requestedPath[0].Length > Hash256.Size + 1
                            ? null
                            : tree.GetNodeByPath(Nibbles.CompactToHexEncode(requestedPath[0], hexPathBuffer), rootHash);
                        lookups++;
                        writer.WriteValue(rlp);
                        responseSize += rlp?.Length ?? 0;
                    }
                    catch (MissingTrieNodeException)
                    {
                        abort = true;
                    }
                    break;
                default:
                    try
                    {
                        byte[] accountPathBytes = requestedPath[0];
                        // A key longer than a hash names no account, so its group is answered like a missing account's.
                        Hash256? storageRoot = accountPathBytes.Length <= Hash256.Size
                            ? GetStorageRootByPath(tree, rootHash, accountPathBytes)
                            : null;
                        lookups++;
                        if (storageRoot is not null)
                        {
                            Hash256 storagePath = new(
                                accountPathBytes.Length == Hash256.Size
                                    ? accountPathBytes
                                    : accountPathBytes.PadRight(Hash256.Size));
                            StorageTree sTree = new(_store.GetTrieStore(storagePath), storageRoot, _logManager);

                            for (int reqStorage = 1; reqStorage < requestedPath.Length && responseSize < byteLimit && lookups < ISnapStateServer.MaxTrieNodeLookups && !cancellationToken.IsCancellationRequested; reqStorage++)
                            {
                                byte[]? sRlp = requestedPath[reqStorage].Length > Hash256.Size + 1
                                    ? null
                                    : sTree.GetNodeByPath(Nibbles.CompactToHexEncode(requestedPath[reqStorage], hexPathBuffer));
                                lookups++;
                                writer.WriteValue(sRlp);
                                responseSize += sRlp?.Length ?? 0;
                            }
                        }
                    }
                    catch (MissingTrieNodeException)
                    {
                        abort = true;
                    }
                    break;
            }
        }

        writer.Dispose();

        return new RlpByteArrayList(builder.ToRlpItemList());
    }

    public (IOwnedReadOnlyList<PathWithAccount>, IByteArrayList) GetAccountRanges(
        Hash256 rootHash,
        in ValueHash256 startingHash,
        in ValueHash256? limitHash,
        long byteLimit,
        CancellationToken cancellationToken)
    {
        if (IsRootMissing(rootHash)) return (ArrayPoolList<PathWithAccount>.Empty(), EmptyByteArrayList.Instance);
        byteLimit = Math.Max(Math.Min(byteLimit, ISnapStateServer.HardResponseByteLimit), 1);

        AccountCollector accounts = new(byteLimit);
        try
        {
            (long _, IOwnedReadOnlyList<byte[]> proofs, _) = GetNodesFromTrieVisitor(
                rootHash,
                startingHash,
                limitHash ?? ValueKeccak.MaxValue,
                byteLimit,
                null,
                null,
                accounts,
                cancellationToken);

            EncodedSnapEntries<PathWithAccount> nodes = accounts.Accounts;
            return (nodes, new ByteArrayListAdapter(proofs));
        }
        catch
        {
            accounts.Accounts.Dispose();
            throw;
        }
    }

    public (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>, IByteArrayList?) GetStorageRanges(
        Hash256 rootHash,
        IReadOnlyList<PathWithAccount> accounts,
        in ValueHash256? startingHash,
        in ValueHash256? limitHash,
        long byteLimit,
        CancellationToken cancellationToken)
    {
        if (IsRootMissing(rootHash)) return (ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>.Empty(), EmptyByteArrayList.Instance);
        byteLimit = Math.Max(Math.Min(byteLimit, ISnapStateServer.HardResponseByteLimit), 1);

        ValueHash256 startingHash1 = startingHash ?? ValueKeccak.Zero;
        ValueHash256 limitHash1 = limitHash ?? ValueKeccak.MaxValue;
        if (limitHash1 == ValueKeccak.Zero)
        {
            limitHash1 = ValueKeccak.MaxValue;
        }

        long responseSize = 0;
        StateTree tree = startingHash1 == ValueKeccak.Zero
            ? new StateTree(new CachedTrieStore(_storeWithReadFlag), _logManager)
            : new StateTree(_storeWithReadFlag, _logManager);

        EncodedStorageRanges responseNodes = new(accounts.Count);
        try
        {
            for (int i = 0; i < accounts.Count; i++)
            {
                if (responseSize > byteLimit || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (responseSize > 1 && (byteLimit - responseSize) < 10000)
                {
                    break;
                }

                Hash256? storageRoot = GetStorageRootByPath(tree, rootHash, accounts[i].Path.Bytes);
                if (storageRoot is null)
                {
                    break;
                }

                Hash256? storagePath = accounts[i].Path.ToCommitment();

                (long innerResponseSize, IOwnedReadOnlyList<byte[]> proofs, bool stoppedEarly) = GetNodesFromTrieVisitor(
                    rootHash,
                    startingHash1,
                    limitHash1,
                    byteLimit - responseSize,
                    storagePath,
                    storageRoot,
                    responseNodes.Collector,
                    cancellationToken);

                if (!responseNodes.TryCompleteAccount())
                {
                    //return proof of absence
                    return (responseNodes, new ByteArrayListAdapter(proofs));
                }

                if (stoppedEarly || startingHash1 != Keccak.Zero)
                {
                    return (responseNodes, new ByteArrayListAdapter(proofs));
                }

                proofs.Dispose();
                responseSize += innerResponseSize;
            }
        }
        catch
        {
            responseNodes.Dispose();
            throw;
        }

        return (responseNodes, EmptyByteArrayList.Instance);
    }

    private (long bytesSize, IOwnedReadOnlyList<byte[]> proofs, bool stoppedEarly) GetNodesFromTrieVisitor(
        Hash256 rootHash,
        in ValueHash256 startingHash,
        in ValueHash256 limitHash,
        long byteLimit,
        Hash256? storage,
        Hash256? storageRoot,
        RangeQueryVisitor.ILeafValueCollector valueCollector,
        CancellationToken cancellationToken)
    {
        PatriciaTree tree = new(_store, _logManager);
        using RangeQueryVisitor visitor = new(startingHash, limitHash, valueCollector, byteLimit, ISnapStateServer.HardResponseNodeLimit, readFlags: _optimizedReadFlags, cancellationToken);
        VisitingOptions opt = new();
        tree.Accept(new NodeRecordVisitorAdapter<TreePathContext>(visitor), rootHash, opt, storageAddr: storage, storageRoot: storageRoot);

        ArrayPoolList<byte[]> proofs = startingHash != Keccak.Zero || visitor.StoppedEarly ? visitor.GetProofs() : ArrayPoolList<byte[]>.Empty();
        return (visitor.GetBytesSize(), proofs, visitor.StoppedEarly);
    }

    private Hash256? GetStorageRootByPath(StateTree tree, Hash256 rootHash, ReadOnlySpan<byte> accountPath)
    {
        try
        {
            ReadOnlySpan<byte> bytes = tree.Get(accountPath, rootHash);
            if (bytes.IsNullOrEmpty())
            {
                return null;
            }

            try
            {
                if (!_decoder.TryDecodeStruct<OffFlag>(bytes, out AccountStruct account))
                {
                    return null;
                }

                return account.HasStorage ? account.StorageRoot.ToCommitment() : Keccak.EmptyTreeHash;
            }
            catch (Exception exception) when (exception is RlpReaderException or IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                return _decoder.Decode(bytes)?.StorageRoot;
            }
        }
        catch (TrieNodeException)
        {
            return null;
        }
        catch (MissingTrieNodeException)
        {
            return null;
        }
    }
}
