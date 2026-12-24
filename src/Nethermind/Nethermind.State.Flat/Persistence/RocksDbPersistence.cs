// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;

namespace Nethermind.State.Flat.Persistence;

/// <param name="trieLayout">The trie nodes this DB leaves out of its trie columns, and its storage key shape; every node is stored, with split storage keys, when null.</param>
/// <param name="snapSstIngestion">Takes the flat leaves and trie nodes it ingests of snap sync batches while it is active.</param>
public class RocksDbPersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, ITrieNodeLog trieNodeLog, SnapSstIngestion snapSstIngestion, IFlatDbConfig? config = null, FlatTrieLayout? trieLayout = null) : IPersistence
{
    private readonly WriteBufferAdjuster _adjuster = new(db, config?.PersistenceWriteBufferFloor ?? WriteBufferAdjuster.DefaultWriteBufferFloor);
    private int _layoutPersisted = BasePersistence.ValidateLayoutReturnFlag(db, FlatLayout.Flat);
    private readonly bool _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), logManager.GetClassLogger<RocksDbPersistence>());
    private readonly PrefetchSampling _prefetchSampling = new();
    private readonly bool _fullAddressStorageKey = trieLayout?.FullAddressStorageKeys ?? false;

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
            // While snap sync ingests columns, its readers read them through the ingestion. Sync batches bypass the
            // trie node log and drain it, so the log holds nothing those reads would miss.
            SnapSstIngestion? ingestion = (flags & ReaderFlags.Sync) != 0 && snapSstIngestion.IsActive ? snapSstIngestion : null;
            BaseTriePersistence.Reader trieReader = new(
                view.GetColumn(FlatDbColumns.StateTopNodes),
                ingestion?.ReadsOf(FlatDbColumns.StateNodes) ?? view.GetColumn(FlatDbColumns.StateNodes),
                ingestion?.ReadsOf(FlatDbColumns.StorageNodes) ?? view.GetColumn(FlatDbColumns.StorageNodes),
                view.GetColumn(FlatDbColumns.FallbackNodes)
            );

            StateId currentState = BasePersistence.ReadCurrentState(view.Snapshot.GetColumn(FlatDbColumns.Metadata));

            return new BasePersistence.Reader<BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>, BaseTriePersistence.Reader>(
                new BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>(
                    new BaseFlatPersistence.Reader(
                        ingestion?.ReadsOf(FlatDbColumns.Account) ?? (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Account),
                        ingestion?.ReadsOf(FlatDbColumns.Storage) ?? (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Storage),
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

        SnapSstIngestion? ingestion = from == StateId.Sync && to == StateId.Sync && snapSstIngestion.IsActive ? snapSstIngestion : null;
        // An atomic batch holds its ingested writes until it commits; a plain one buffers them as it makes them.
        SnapSstIngestion.Transaction? transaction = atomic ? ingestion?.StartTransaction() : null;
        try
        {
            IWriteBatch accountBatch = IngestedWriter(FlatDbColumns.Account) ?? _adjuster.Wrap(batch, FlatDbColumns.Account, flags);
            IWriteBatch storageBatch = IngestedWriter(FlatDbColumns.Storage) ?? _adjuster.Wrap(batch, FlatDbColumns.Storage, flags);
            IWriteBatch stateTopNodesBatch = logBatch.Wrap(FlatDbColumns.StateTopNodes, _adjuster.Wrap(batch, FlatDbColumns.StateTopNodes, flags));
            IWriteBatch stateNodesBatch = IngestedWriter(FlatDbColumns.StateNodes) ?? logBatch.Wrap(FlatDbColumns.StateNodes, _adjuster.Wrap(batch, FlatDbColumns.StateNodes, flags));
            IWriteBatch storageNodesBatch = IngestedWriter(FlatDbColumns.StorageNodes) ?? logBatch.Wrap(FlatDbColumns.StorageNodes, _adjuster.Wrap(batch, FlatDbColumns.StorageNodes, flags));
            IWriteBatch fallbackNodesBatch = logBatch.Wrap(FlatDbColumns.FallbackNodes, _adjuster.Wrap(batch, FlatDbColumns.FallbackNodes, flags));

            BaseTriePersistence.WriteBatch trieWriteBatch = new(
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
                ingestion?.ReadsOf(FlatDbColumns.StateNodes, forWriteBatch: true) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateNodes),
                ingestion?.ReadsOf(FlatDbColumns.StorageNodes, forWriteBatch: true) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StorageNodes),
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.FallbackNodes),
                stateTopNodesBatch,
                stateNodesBatch,
                storageNodesBatch,
                fallbackNodesBatch,
                flags,
                activeLayout?.ElideStorageLeaves == true,
                activeLayout?.ElideStateLeaves == true,
                nodesOutsideSnapshot: from == StateId.Sync || to == StateId.Sync || trieNodeLog is not NullTrieNodeLog);

            StateId fromCopy = from;
            StateId toCopy = to;

            BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch> flatWriteBatch = new(
                new BaseFlatPersistence.WriteBatch(
                    ingestion?.ReadsOf(FlatDbColumns.Account, forWriteBatch: true) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                    ingestion?.ReadsOf(FlatDbColumns.Storage, forWriteBatch: true) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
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
                AtomicPersistenceBatch atomicBatch = new((IAtomicColumnsWriteBatch<FlatDbColumns>)batch, dbSnap, from, to, FlatLayout.Flat, ElidesNodes, _rlpWrapSlots && Volatile.Read(ref _layoutPersisted) == 0, MarkLayoutCommitted, db, flags, _adjuster, logManager.GetClassLogger<RocksDbPersistence>(), transaction);
                return new BasePersistence.AtomicWriteBatch<BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch>(flatWriteBatch, trieWriteBatch, metadata, atomicBatch);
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
                transaction?.Dispose();
                logBatch.Dispose();
                dbSnap.Dispose();
            }
            throw;
        }

        IWriteBatch? IngestedWriter(FlatDbColumns column) => transaction is not null ? transaction.WriterOf(column) : ingestion?.WriterOf(column);
    }

}
