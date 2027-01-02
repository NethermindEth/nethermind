// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;
using Nethermind.Trie;

namespace Nethermind.Xdc;

/// <summary>
/// Runs the XDC trie node state sync for the flat backend on the patricia trie store, and imports the synced pivot's state
/// into flat when the sync finalizes.
/// </summary>
/// <remarks>
/// <para>
/// A trie node sync written straight into flat can leave flat leaves missing after a restart, and stale storage when the
/// sync moves to another root. The patricia store keys nodes by hash too, so it has neither problem, and the flat state
/// is copied from it once, from a complete trie. XDC peers serve no snap sync, so this is how an XDC node gets a flat state.
/// </para>
/// <para>
/// An intermediate root is published through <see cref="FlatSyncState"/> with a reader that walks the staged trie, so
/// consensus code can read it as it reads an intermediate root synced into flat.
/// </para>
/// <para>
/// The first node saved wipes the flat DB, which marks it as wiped for a state sync, and finalization blocks until the
/// import completes. A crash in between leaves the mark, so the next start stays on flat rather than taking the staged nodes for
/// a patricia state, finds the synced nodes in place, and repeats the import.
/// </para>
/// </remarks>
public sealed class XdcFlatTreeSyncStore(
    PatriciaTreeSyncStore trie,
    INodeStorage nodeStorage,
    IPersistence persistence,
    IPersistenceManager persistenceManager,
    FlatSyncState syncState,
    IProcessExitSource processExitSource,
    ILogManager logManager,
    IHistoryPivotSeeder? historyPivotSeeder = null) : ITreeSyncStore
{
    private readonly ILogger _logger = logManager.GetClassLogger<XdcFlatTreeSyncStore>();
    private readonly ITreeSyncStore _trie = trie;
    private readonly Importer _importer = new(nodeStorage, new SyncBatchPersistence(persistence), logManager);
    private readonly Lock _stagingLock = new();
    private bool _staging;

    /// <inheritdoc/>
    public bool InvalidatesNodes => _trie.InvalidatesNodes;

    /// <inheritdoc/>
    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => _trie.NodeExists(address, path, hash);

    /// <inheritdoc/>
    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode) =>
        _trie.NodeExists(address, path, hash, out mayHaveMismatchedNode);

    /// <inheritdoc/>
    public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => _trie.RemoveMismatchedNode(address, path, hash);

    /// <inheritdoc/>
    public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
    {
        MarkStaging();
        _trie.SaveNode(address, path, hash, data);
    }

    /// <inheritdoc/>
    public void EnsureStorageEmpty(in ValueHash256 address) => _trie.EnsureStorageEmpty(address);

    /// <inheritdoc/>
    /// <remarks>A root the trie store holds back for verification counts, as does one it already persisted.</remarks>
    public bool HasStagedRoot(BlockHeader pivotHeader) =>
        _trie.HasStagedRoot(pivotHeader) || IsRootPersisted(pivotHeader);

    /// <inheritdoc/>
    public void PublishVerifiedRoot(BlockHeader pivotHeader)
    {
        if (_trie.HasStagedRoot(pivotHeader)) _trie.PublishVerifiedRoot(pivotHeader);
        else if (!IsRootPersisted(pivotHeader)) throw new InvalidOperationException("The requested sync root is not staged.");

        syncState.Publish(new StateId(pivotHeader), new StagedTriePersistenceReader(nodeStorage, new StateId(pivotHeader)));
    }

    /// <inheritdoc/>
    public void ReleaseVerifiedRoot()
    {
        _trie.ReleaseVerifiedRoot();
        syncState.Clear();
    }

    /// <inheritdoc/>
    public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken) => _trie.VerifyState(pivotHeader, cancellationToken);

    /// <inheritdoc/>
    public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => _trie.CreateVerificationContext(rootNodeData);

    /// <inheritdoc/>
    public void FinalizeSync(BlockHeader pivotHeader) => FinalizeSync(pivotHeader, CancellationToken.None);

    /// <inheritdoc/>
    /// <remarks>
    /// Finalizes the trie store, then wipes whatever an interrupted import left in flat, starts the flat history at the
    /// pivot and copies the pivot's state into flat, which advances the flat state pointer to it. The import stops when the
    /// state sync or the process does, leaving the flat DB marked as wiped for a state sync.
    /// </remarks>
    public void FinalizeSync(BlockHeader pivotHeader, CancellationToken cancellationToken)
    {
        Hash256 pivotStateRoot = pivotHeader.StateRoot ?? throw new InvalidOperationException(
            $"Sync pivot header {pivotHeader.Number} has no state root; cannot import its state into flat.");

        _trie.FinalizeSync(pivotHeader, cancellationToken);
        syncState.Clear();

        persistence.Clear();
        historyPivotSeeder?.SeedPivot(pivotHeader.Number, pivotStateRoot);

        if (_logger.IsInfo) _logger.Info($"Importing the state synced at {pivotHeader.ToString(BlockHeader.Format.Short)} from the patricia trie into flat.");
        // The sync runner calls this synchronously, and nothing may process a block on the pivot before the import ends.
        using CancellationTokenSource importCancellation = CancellationTokenSource.CreateLinkedTokenSource(processExitSource.Token, cancellationToken);
        _importer.Copy(new StateId(pivotHeader), importCancellation.Token).GetAwaiter().GetResult();

        persistenceManager.ResetPersistedStateId();
        if (_logger.IsInfo) _logger.Info($"Flat now holds the state of {pivotHeader.ToString(BlockHeader.Format.Short)}. With FlatDb.DropPruningTrieState=true, the next start deletes the patricia trie state it was imported from.");
    }

    private void MarkStaging()
    {
        if (Volatile.Read(ref _staging)) return;

        lock (_stagingLock)
        {
            if (_staging) return;

            // Also with a state in flat, as a new node has its genesis: a restart would take that state for the node's own,
            // and FlatDb.DropPruningTrieState would then delete the staged trie.
            persistence.Clear();
            // Nothing else writes flat while the trie is staged, so a hard kill would leave the wipe to be redone.
            persistence.Flush();
            // Without this, the node keeps answering that it has the wiped state.
            persistenceManager.ResetPersistedStateId();
            Volatile.Write(ref _staging, true);
        }
    }

    private bool IsRootPersisted(BlockHeader pivotHeader) =>
        pivotHeader.StateRoot is { } stateRoot
        && (stateRoot == Keccak.EmptyTreeHash || nodeStorage.KeyExists(null, TreePath.Empty, stateRoot));

    /// <summary>Writes the import's data batches as sync batches, which leave the state pointer and the wipe mark alone.</summary>
    /// <remarks>
    /// <see cref="Importer"/> writes its data from the current state to itself, which persists that state as the pointer
    /// and drops the mark. A crash after its first flush would then restart the node on the patricia trie store's staged
    /// nodes. Only the final batch, from the current state to the pivot, advances the pointer, after the data is flushed.
    /// </remarks>
    private sealed class SyncBatchPersistence(IPersistence inner) : IPersistence
    {
        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => inner.CreateReader(flags);

        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
            from == to ? inner.CreateWriteBatch(StateId.Sync, StateId.Sync, flags) : inner.CreateWriteBatch(from, to, flags);

        public void Flush() => inner.Flush();

        public void Clear() => inner.Clear();
    }
}
