// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;

namespace Nethermind.State.Flat.Persistence;

/// <param name="trieLayout">The trie nodes this DB leaves out of its trie columns; every node is stored when null.</param>
/// <param name="disposeStack">Stops the storage bucket cleanup before the DB is disposed; without it the cleanup thread is left running.</param>
/// <param name="snapLeafIngestion">Takes the flat leaves, and optionally the trie nodes, of snap sync batches while it is active.</param>
public class RocksDbPersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, ITrieNodeLog trieNodeLog, IFlatDbConfig? config = null, FlatTrieLayout? trieLayout = null,
    IDisposableStack? disposeStack = null, SnapLeafIngestion? snapLeafIngestion = null) : IPersistence
{
    // Shared by the readers, which record the buckets they rebuild, and the block batches, which decide buckets from them.
    private readonly StorageBucketCounts? _bucketCounts = trieLayout is { StorageTrieBucketSize: > 1 } ? new StorageBucketCounts() : null;

    // Taken by every batch commit, so the bucket cleanup can check a node and delete it with no commit in between.
    private readonly Lock _commitLock = new();
    private StorageBucketCleanup? _bucketCleanup;

    /// <summary>The cleanup of the nodes block batches store without knowing their slot counts; null without buckets.</summary>
    internal StorageBucketCleanup? BucketCleanup
    {
        get
        {
            if (_bucketCleanup is not null || trieLayout is not { StorageTrieBucketSize: > 1 } || trieNodeLog is not NullTrieNodeLog) return _bucketCleanup;
            lock (_commitLock)
            {
                if (_bucketCleanup is not null) return _bucketCleanup;
                StorageBucketCleanup cleanup = new(db, () => CreateReader(), _commitLock, trieLayout.StorageTrieBucketSize,
                    logManager.GetClassLogger<StorageBucketCleanup>());
                disposeStack?.Push(cleanup);
                return _bucketCleanup = cleanup;
            }
        }
    }

    private readonly WriteBufferAdjuster _adjuster = new(db, config?.PersistenceWriteBufferFloor ?? WriteBufferAdjuster.DefaultWriteBufferFloor);
    private int _layoutPersisted = BasePersistence.ValidateLayoutReturnFlag(db, FlatLayout.Flat);
    private readonly bool _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), logManager.GetClassLogger<RocksDbPersistence>());
    private readonly PrefetchSampling _prefetchSampling = new();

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
            // While snap sync ingests the trie node columns, reads of them see the nodes buffered for ingestion. Sync
            // batches bypass the trie node log and drain it, so the log holds nothing those reads would miss.
            SnapLeafIngestion? ingestion = snapLeafIngestion is { IsActive: true } ? snapLeafIngestion : null;
            BaseTriePersistence.Reader trieReader = new(
                view.GetColumn(FlatDbColumns.StateTopNodes),
                ingestion?.BufferedReadsOf(FlatDbColumns.StateNodes) ?? view.GetColumn(FlatDbColumns.StateNodes),
                ingestion?.BufferedReadsOf(FlatDbColumns.StorageNodes) ?? view.GetColumn(FlatDbColumns.StorageNodes),
                view.GetColumn(FlatDbColumns.FallbackNodes)
            );

            StateId currentState = BasePersistence.ReadCurrentState(view.Snapshot.GetColumn(FlatDbColumns.Metadata));

            return new BasePersistence.Reader<BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>, BaseTriePersistence.Reader>(
                new BasePersistence.ToHashedFlatReader<BaseFlatPersistence.Reader>(
                    new BaseFlatPersistence.Reader(
                        (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Account),
                        (ISortedKeyValueStore)view.Snapshot.GetColumn(FlatDbColumns.Storage),
                        isPreimageMode: false,
                        rlpWrapSlots: _rlpWrapSlots
                    ),
                    sampling: _prefetchSampling
                ),
                trieReader,
                currentState,
                view,
                trieLayout,
                _bucketCounts
            );
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags)
    {
        // Sync and import batches scan the trie columns for range deletes, so the log is merged into RocksDB before
        // the snapshot they scan is taken, and they bypass it.
        bool bypass = from == StateId.Sync || to == StateId.Sync || flags.HasFlag(WriteFlags.DisableWAL);
        if (bypass) trieNodeLog.Drain();

        IColumnDbSnapshot<FlatDbColumns> dbSnap = db.CreateSnapshot();
        StateId currentState = BasePersistence.ReadCurrentState(dbSnap.GetColumn(FlatDbColumns.Metadata));
        // During a migration a moved leaf may not be in flat yet, so it is stored as it is; reads use a stored leaf as it is.
        FlatTrieLayout? activeLayout = trieLayout != FlatTrieLayout.Full && trieLayout is not null &&
            BasePersistence.ReadMigrationCursor(dbSnap.GetColumn(FlatDbColumns.Metadata)) is null ? trieLayout : null;
        if (from != StateId.Sync && to != StateId.Sync && currentState != from)
        {
            dbSnap.Dispose();
            throw new InvalidOperationException($"Attempted to apply snapshot on top of wrong state. Snapshot from: {from}, Db state: {currentState}");
        }

        IColumnsWriteBatch<FlatDbColumns> batch = db.StartWriteBatch();
        ITrieNodeLog.IWriteBatch logBatch;
        try
        {
            logBatch = trieNodeLog.StartWriteBatch(batch, bypass);
        }
        catch
        {
            batch.Clear();
            batch.Dispose();
            dbSnap.Dispose();
            throw;
        }

        SnapLeafIngestion? ingestion = from == StateId.Sync && to == StateId.Sync && snapLeafIngestion is { IsActive: true } ? snapLeafIngestion : null;
        IWriteBatch accountBatch = ingestion?.WriterOf(FlatDbColumns.Account) ?? _adjuster.Wrap(batch, FlatDbColumns.Account, flags);
        IWriteBatch storageBatch = ingestion?.WriterOf(FlatDbColumns.Storage) ?? _adjuster.Wrap(batch, FlatDbColumns.Storage, flags);
        IWriteBatch stateTopNodesBatch = logBatch.Wrap(FlatDbColumns.StateTopNodes, _adjuster.Wrap(batch, FlatDbColumns.StateTopNodes, flags));
        IWriteBatch stateNodesBatch = ingestion?.WriterOf(FlatDbColumns.StateNodes) ?? logBatch.Wrap(FlatDbColumns.StateNodes, _adjuster.Wrap(batch, FlatDbColumns.StateNodes, flags));
        IWriteBatch storageNodesBatch = ingestion?.WriterOf(FlatDbColumns.StorageNodes) ?? logBatch.Wrap(FlatDbColumns.StorageNodes, _adjuster.Wrap(batch, FlatDbColumns.StorageNodes, flags));
        IWriteBatch fallbackNodesBatch = logBatch.Wrap(FlatDbColumns.FallbackNodes, _adjuster.Wrap(batch, FlatDbColumns.FallbackNodes, flags));

        BaseTriePersistence.WriteBatch trieWriteBatch = new(
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
            ingestion?.BufferedReadsOf(FlatDbColumns.StateNodes) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateNodes),
            ingestion?.BufferedReadsOf(FlatDbColumns.StorageNodes) ?? (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StorageNodes),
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

        // Read by the disposer below, which runs only after the assignment.
        BasePersistence.WriteBatch<BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch> writeBatch = null!;
        writeBatch = new(
            new BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>(
                new BaseFlatPersistence.WriteBatch(
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
                    accountBatch,
                    storageBatch,
                    flags,
                    rlpWrapSlots: _rlpWrapSlots
                )
            ),
            trieWriteBatch,
            batch.GetColumnBatch(FlatDbColumns.Metadata),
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
                        BasePersistence.RecordLayoutOnFirstBatch(batch.GetColumnBatch(FlatDbColumns.Metadata), ref _layoutPersisted, FlatLayout.Flat, trieLayout is not null && trieLayout != FlatTrieLayout.Full);
                    batchWritten = true;
                    lock (_commitLock) batch.Dispose();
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
        // A sync or import batch writes flat ranges and nodes out of order, and the trie node log holds nodes the snapshot
        // does not show, so neither can tell a bucket; they store the nodes, which reads use as they are.
        if (activeLayout is not { StorageTrieBucketSize: > 1 } || bypass || trieNodeLog is not NullTrieNodeLog) return writeBatch;

        return new StorageBucketWriteBatch(
            writeBatch,
            new BaseFlatPersistence.Reader(
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
                rlpWrapSlots: _rlpWrapSlots),
            trieWriteBatch,
            activeLayout.StorageTrieBucketSize,
            _bucketCounts!,
            BucketCleanup);
    }

}
