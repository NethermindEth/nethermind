// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;

namespace Nethermind.Synchronization.FastSync;

public class PatriciaTreeSyncStore(
    INodeStorage nodeStorage,
    IStateBoundaryWriter stateBoundary,
    ILogManager logManager,
    [KeyFilter(DbNames.Code)] IDb? codeDb = null,
    ISyncConfig? syncConfig = null,
    FullStateFinder? fullStateFinder = null) : ITreeSyncStore
{
    private readonly ILogger _logger = logManager.GetClassLogger<PatriciaTreeSyncStore>();
    private Hash256? _stagedRootHash;
    private byte[]? _stagedRootData;
    private Hash256? _verifiedRootHash;

    public PatriciaTreeSyncStore(INodeStorage nodeStorage, IStateBoundaryWriter stateBoundary, ILogManager logManager)
        : this(nodeStorage, stateBoundary, logManager, null, null)
    {
    }

    /// <summary>Creates a store that does not invalidate a full state finder.</summary>
    public PatriciaTreeSyncStore(
        INodeStorage nodeStorage,
        IStateBoundaryWriter stateBoundary,
        ILogManager logManager,
        [KeyFilter(DbNames.Code)] IDb? codeDb,
        ISyncConfig? syncConfig)
        : this(nodeStorage, stateBoundary, logManager, codeDb, syncConfig, fullStateFinder: null)
    {
    }

    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) =>
        NodeExists(address, in path, in hash, out _);

    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode)
    {
        mayHaveMismatchedNode = false;
        return nodeStorage.KeyExists(address, path, hash);
    }

    // Nodes are keyed by hash too, so the node of another root never takes the place of one at the same path.
    public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) { }

    // For the same reason, a received node never needs the stored node at its path dropped.
    public bool InvalidatesNodes => false;

    public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
    {
        if (syncConfig?.VerifyTrieOnStateSyncFinished == true) _verifiedRootHash = null;

        if (syncConfig?.VerifyTrieOnStateSyncFinished == true && address is null && path == TreePath.Empty)
        {
            _stagedRootHash = new Hash256(in hash);
            _stagedRootData = data.ToArray();
            return;
        }

        nodeStorage.Set(address, path, hash, data);
    }

    public void EnsureStorageEmpty(in ValueHash256 address) { }

    public bool HasStagedRoot(BlockHeader pivotHeader) =>
        syncConfig?.VerifyTrieOnStateSyncFinished == true
        && pivotHeader.StateRoot is { } expectedRoot
        && _stagedRootHash == expectedRoot
        && _stagedRootData is not null;

    public void PublishVerifiedRoot(BlockHeader pivotHeader)
    {
        if (syncConfig?.VerifyTrieOnStateSyncFinished != true)
            throw new InvalidOperationException("Publishing a verified root requires trie verification to be enabled.");

        PersistVerifiedRoot(pivotHeader, finalizing: false);
        ClearVerificationState();
    }

    public void FinalizeSync(BlockHeader pivotHeader)
    {
        if (syncConfig?.VerifyTrieOnStateSyncFinished == true)
        {
            PersistVerifiedRoot(pivotHeader, finalizing: true);
        }

        nodeStorage.Flush(onlyWal: false);
        // Records the floor reported through eth_capabilities.
        stateBoundary.OldestStateBlock = pivotHeader.Number;
        fullStateFinder?.SetCompletedPivot(pivotHeader);

        ClearVerificationState();
    }

    public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken)
    {
        _verifiedRootHash = null;
        if (codeDb is null) return false;
        if (pivotHeader.StateRoot is not { } stateRoot) return false;

        if (_stagedRootHash is { } stagedRoot)
        {
            if (stagedRoot != stateRoot || _stagedRootData is null)
            {
                // A failed attempt can leave only an in-memory root. Discard it when the next attempt targets a
                // different root; it must never be used to verify that attempt or become visible during finalization.
                _stagedRootHash = null;
                _stagedRootData = null;
                if (stateRoot != Keccak.EmptyTreeHash && !nodeStorage.KeyExists(null, TreePath.Empty, stateRoot)) return false;
            }
        }

        byte[]? rootNodeData = _stagedRootData ?? nodeStorage.Get(null, TreePath.Empty, stateRoot.ValueHash256);
        if (stateRoot != Keccak.EmptyTreeHash && rootNodeData is null) return false;
        if (rootNodeData is not null && ValueKeccak.Compute(rootNodeData) != stateRoot.ValueHash256) return false;

        IScopedTrieStore rawStore = new RawScopedTrieStore(nodeStorage, null);
        IScopedTrieStore verificationStore = rootNodeData is null
            ? rawStore
            : new StagedRootTrieStore(rawStore, stateRoot, rootNodeData);
        verificationStore = new HashVerifyingTrieStore(verificationStore);
        StateTree stateTree = new(verificationStore, logManager)
        {
            RootHash = stateRoot
        };

        TrieStatsCollector collector = new(codeDb, logManager, cancellationToken, expectAccounts: true, verifyCodeHashes: true);
        stateTree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), stateRoot, new VisitingOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            FullScanMemoryBudget = 16.GiB,
        });
        collector.Finish();
        cancellationToken.ThrowIfCancellationRequested();
        bool verified = collector.Stats.MissingNodes == 0;
        if (verified)
        {
            _verifiedRootHash = stateRoot;
            if (_logger.IsInfo) _logger.Info($"Stats after finishing state \n{collector.Stats}");
        }
        return verified;
    }

    private void PersistVerifiedRoot(BlockHeader pivotHeader, bool finalizing)
    {
        Hash256 expectedRoot = pivotHeader.StateRoot ?? throw new InvalidOperationException(
            $"Sync pivot header {pivotHeader.Number} has no state root; cannot {(finalizing ? "finalize state sync" : "publish state sync root")}.");

        if (_verifiedRootHash != expectedRoot)
            throw new InvalidOperationException($"Pivot state root {expectedRoot} was not verified before {(finalizing ? "finalization" : "publication")}.");

        if (_stagedRootHash is { } stagedRoot)
        {
            if (stagedRoot != expectedRoot || _stagedRootData is not { } stagedRootData)
                throw new InvalidOperationException($"Staged state root {stagedRoot} does not match pivot state root {expectedRoot}.");

            if (expectedRoot != Keccak.EmptyTreeHash)
                nodeStorage.Set(null, TreePath.Empty, stagedRoot.ValueHash256, stagedRootData);
        }
        else if (expectedRoot != Keccak.EmptyTreeHash && !nodeStorage.KeyExists(null, TreePath.Empty, expectedRoot))
        {
            throw new InvalidOperationException($"Pivot state root {expectedRoot} is not present in the node store.");
        }
    }

    private void ClearVerificationState()
    {
        _stagedRootHash = null;
        _stagedRootData = null;
        _verifiedRootHash = null;
    }

    public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) =>
        new PatriciaVerificationContext(nodeStorage, rootNodeData, logManager);

    private sealed class StagedRootTrieStore(
        IScopedTrieStore inner,
        Hash256 rootHash,
        byte[] rootNodeData) : IScopedTrieStore
    {
        // Keep the staged root on the resolver path so hash-keyed visitors load it through LoadRlp.
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) =>
            path == TreePath.Empty && hash == rootHash
                ? new TrieNode(NodeType.Unknown, rootHash)
                : inner.FindCachedOrUnknown(in path, hash);

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            path == TreePath.Empty && hash == rootHash
                ? rootNodeData
                : inner.LoadRlp(in path, hash, flags);

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            path == TreePath.Empty && hash == rootHash
                ? rootNodeData
                : inner.TryLoadRlp(in path, hash, flags);

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) => inner.GetStorageTrieNodeResolver(address);

        public INodeStorage.KeyScheme Scheme => inner.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
            inner.BeginCommit(root, writeFlags);
    }

    private sealed class HashVerifyingTrieStore(ITrieNodeResolver inner) : IScopedTrieStore
    {
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => inner.FindCachedOrUnknown(in path, hash);

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            VerifyHash(inner.LoadRlp(in path, hash, flags), hash);

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            VerifyHash(inner.TryLoadRlp(in path, hash, flags), hash);

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) =>
            new HashVerifyingTrieStore(inner.GetStorageTrieNodeResolver(address));

        public INodeStorage.KeyScheme Scheme => inner.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
            throw new NotSupportedException("Trie verification uses a read-only resolver.");

        // Embedded children are covered by the parent RLP hash. A mismatch is reported through the visitor's
        // existing missing-node accounting, without decoding the hash-referenced bytes.
        private static byte[]? VerifyHash(byte[]? rlp, Hash256 expectedHash) =>
            rlp is null || ValueKeccak.Compute(rlp) == expectedHash.ValueHash256 ? rlp : null;
    }

    private class PatriciaVerificationContext(
        INodeStorage nodeStorage,
        byte[] rootNodeData,
        ILogManager logManager) : ITreeSyncVerificationContext
    {
        private readonly StateTree _stateTree = CreateStateTree(nodeStorage, rootNodeData, logManager);

        private static StateTree CreateStateTree(INodeStorage nodeStorage, byte[] rootNodeData, ILogManager logManager)
        {
            StateTree stateTree = new(new RawScopedTrieStore(nodeStorage, null), logManager);
            stateTree.RootRef = new TrieNode(NodeType.Unknown, rootNodeData);
            return stateTree;
        }

        public Account? GetAccount(Hash256 addressHash) =>
            _stateTree.Get(addressHash);

        public void Dispose() { }
    }
}
