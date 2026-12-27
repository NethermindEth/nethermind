// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence.TrieNodeLog;

namespace Nethermind.State.Flat.Persistence;

/// <param name="trieLayout">The trie nodes this DB leaves out of its trie columns, and its storage key shape; every node is stored, with split storage keys, when null.</param>
public class RocksDbPersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, ITrieNodeLog trieNodeLog, IFlatDbConfig? config = null, FlatTrieLayout? trieLayout = null) : IPersistence
{
    private readonly WriteBufferAdjuster _adjuster = new(db, config?.PersistenceWriteBufferFloor ?? WriteBufferAdjuster.DefaultWriteBufferFloor);
    private int _layoutPersisted = BasePersistence.ValidateLayoutReturnFlag(db, FlatLayout.Flat);
    private readonly bool _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), logManager.GetClassLogger<RocksDbPersistence>());
    private readonly PrefetchSampling _prefetchSampling = new();
    private readonly bool _fullAddressStorageKey = trieLayout?.FullAddressStorageKeys ?? false;
    private readonly bool _colocatedStorageNodes = trieLayout?.ColocatedStorageNodes ?? false;
    private readonly bool _colocatedStateNodes = trieLayout?.ColocatedStateNodes ?? false;
    private FlatDbColumns StateNodesColumn => _colocatedStateNodes ? FlatDbColumns.Account : FlatDbColumns.StateNodes;
    private FlatDbColumns StorageNodesColumn => _colocatedStorageNodes ? FlatDbColumns.Storage : FlatDbColumns.StorageNodes;

    private bool ElidesNodes => trieLayout is not null && trieLayout != FlatTrieLayout.Full;

    public void Flush()
    {
        trieNodeLog.Drain();
        db.Flush();
    }

    public void Clear()
    {
        // The wipe is on record before the log drops generations the database still counts on.
        BasePersistence.MarkWipeStarted(db);
        trieNodeLog.Clear();
        BasePersistence.ClearAllColumns(db);
    }

    public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
    {
        ITrieNodeLog.IView view = trieNodeLog.OpenView(db, flags);
        try
        {
            BaseTriePersistence.Reader trieReader = new(
                view.GetColumn(FlatDbColumns.StateTopNodes),
                view.GetColumn(StateNodesColumn),
                view.GetColumn(StorageNodesColumn),
                view.GetColumn(FlatDbColumns.FallbackNodes),
                _colocatedStorageNodes,
                _colocatedStateNodes
            );

            StateId currentState = BasePersistence.ReadCurrentState(view.Snapshot.GetColumn(FlatDbColumns.Metadata));

            return new BasePersistence.Reader<BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>, BaseTriePersistence.Reader>(
                new BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>(
                    new BaseFlatPersistence.Reader(
                        (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Account),
                        (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Storage),
                        isPreimageMode: false,
                        rlpWrapSlots: _rlpWrapSlots,
                        fullAddressStorageKey: _fullAddressStorageKey
                    ),
                    sampling: _prefetchSampling
                ),
                trieReader,
                currentState,
                view,
                trieLayout
            );
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags) => CreateWriteBatch(from, to, flags, atomic: false);

    private void MarkLayoutCommitted() => Volatile.Write(ref _layoutPersisted, 1);

    /// <inheritdoc/>
    public IPersistence.IAtomicPersistenceBatch CreateAtomicWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
        (IPersistence.IAtomicPersistenceBatch)CreateWriteBatch(from, to, flags, atomic: true);

    private IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags, bool atomic)
    {
        // Sync and import batches scan the trie columns for range deletes, so the log is merged into RocksDB before
        // the snapshot they scan is taken, and they bypass it.
        bool bypass = atomic || from == StateId.Sync || to == StateId.Sync || flags.HasFlag(WriteFlags.DisableWAL);
        if (bypass) trieNodeLog.Drain();

        IColumnDbSnapshot<FlatDbColumns> dbSnap = BasePersistence.CreateWriteSnapshot(db, from, to);
        // During a migration a moved leaf may not be in flat yet, so it is stored as it is; reads use a stored leaf as it is.
        FlatTrieLayout? activeLayout = trieLayout != FlatTrieLayout.Full && trieLayout is not null &&
            BasePersistence.ReadMigrationCursor(dbSnap.GetColumn(FlatDbColumns.Metadata)) is null ? trieLayout : null;
        IColumnsWriteBatch<FlatDbColumns> batch;
        try
        {
            batch = atomic ? db.StartAtomicWriteBatch() : db.StartWriteBatch();
        }
        catch
        {
            dbSnap.Dispose();
            throw;
        }

        ITrieNodeLog.IWriteBatch logBatch;
        try
        {
            logBatch = atomic ? NullTrieNodeLog.Instance : trieNodeLog.StartWriteBatch(batch, bypass);
        }
        catch
        {
            batch.Clear();
            batch.Dispose();
            dbSnap.Dispose();
            throw;
        }

        try
        {
            IWriteBatch accountBatch = _adjuster.Wrap(batch, FlatDbColumns.Account, flags);
            IWriteBatch storageBatch = _adjuster.Wrap(batch, FlatDbColumns.Storage, flags);
            IWriteBatch stateTopNodesBatch = logBatch.Wrap(FlatDbColumns.StateTopNodes, _adjuster.Wrap(batch, FlatDbColumns.StateTopNodes, flags));
            IWriteBatch stateNodesBatch = _colocatedStateNodes
                ? accountBatch
                : logBatch.Wrap(FlatDbColumns.StateNodes, _adjuster.Wrap(batch, FlatDbColumns.StateNodes, flags));
            // The trie node log covers only the trie columns, so colocated storage nodes need it off, as conversion does.
            IWriteBatch storageNodesBatch = _colocatedStorageNodes
                ? storageBatch
                : logBatch.Wrap(FlatDbColumns.StorageNodes, _adjuster.Wrap(batch, FlatDbColumns.StorageNodes, flags));
            IWriteBatch fallbackNodesBatch = logBatch.Wrap(FlatDbColumns.FallbackNodes, _adjuster.Wrap(batch, FlatDbColumns.FallbackNodes, flags));

            BaseTriePersistence.WriteBatch trieWriteBatch = new(
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
                (ISortedKeyValueStore)dbSnap.GetColumn(StateNodesColumn),
                (ISortedKeyValueStore)dbSnap.GetColumn(StorageNodesColumn),
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.FallbackNodes),
                stateTopNodesBatch,
                stateNodesBatch,
                storageNodesBatch,
                fallbackNodesBatch,
                flags,
                activeLayout?.ElideStorageLeaves == true,
                activeLayout?.ElideStateLeaves == true,
                nodesOutsideSnapshot: from == StateId.Sync || to == StateId.Sync || trieNodeLog is not NullTrieNodeLog,
                colocatedStorageNodes: _colocatedStorageNodes,
                colocatedStateNodes: _colocatedStateNodes);

            StateId fromCopy = from;
            StateId toCopy = to;

            BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch> flatWriteBatch = new(
                new BaseFlatPersistence.WriteBatch(
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
                    accountBatch,
                    storageBatch,
                    flags,
                    rlpWrapSlots: _rlpWrapSlots,
                    fullAddressStorageKey: _fullAddressStorageKey
                )
            );
            IWriteOnlyKeyValueStore metadata = batch.GetColumnBatch(FlatDbColumns.Metadata);
            if (atomic)
            {
                AtomicPersistenceBatch transaction = new((IAtomicColumnsWriteBatch<FlatDbColumns>)batch, dbSnap, from, to, FlatLayout.Flat, ElidesNodes, _rlpWrapSlots && Volatile.Read(ref _layoutPersisted) == 0, MarkLayoutCommitted, db, flags, _adjuster, logManager.GetClassLogger<RocksDbPersistence>());
                return new BasePersistence.AtomicWriteBatch<BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch>(flatWriteBatch, trieWriteBatch, metadata, transaction);
            }

            // Read by the disposer below, which runs only after the assignment.
            BasePersistence.WriteBatch<BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch> writeBatch = null!;
            writeBatch = new(
                flatWriteBatch,
                trieWriteBatch,
                metadata,
                new Reactive.AnonymousDisposable(() =>
                {
                    // The log is made durable and its version put into this batch's metadata before RocksDB commits, and
                    // confirmed to the log only once RocksDB has committed and flushed its WAL.
                    bool batchWritten = false;
                    try
                    {
                        // Before anything is committed or recorded: the finally clears the RocksDB batch, and the log batch,
                        // disposed without a commit, truncates what it appended.
                        if (writeBatch.IsAborted) return;

                        logBatch.Commit();
                        if (fromCopy != StateId.Sync && toCopy != StateId.Sync)
                            BasePersistence.SetCurrentState(batch.GetColumnBatch(FlatDbColumns.Metadata), toCopy);
                        if (_rlpWrapSlots)
                            BasePersistence.RecordLayoutOnFirstBatch(batch.GetColumnBatch(FlatDbColumns.Metadata), ref _layoutPersisted, FlatLayout.Flat, ElidesNodes);
                        batchWritten = true;
                        batch.Dispose();
                        if (!flags.HasFlag(WriteFlags.DisableWAL))
                        {
                            // A log-backed batch needs the sync to throw, so a version RocksDB did not make durable is never confirmed;
                            // without the log the WAL flush keeps its previous error handling.
                            if (bypass || trieNodeLog is NullTrieNodeLog) db.Flush(onlyWal: true);
                            else db.SyncWal();
                        }
                        logBatch.Confirm();
                    }
                    finally
                    {
                        if (!batchWritten)
                        {
                            // Aborted, or the log side failed, so nothing of this batch may reach RocksDB.
                            batch.Clear();
                            batch.Dispose();
                        }
                        dbSnap.Dispose();
                        _adjuster.OnBatchDisposed();
                        logBatch.Dispose();
                    }
                })
            );
            return writeBatch;
        }
        catch
        {
            try
            {
                batch.Clear();
                batch.Dispose();
            }
            finally
            {
                logBatch.Dispose();
                dbSnap.Dispose();
            }
            throw;
        }
    }

}
