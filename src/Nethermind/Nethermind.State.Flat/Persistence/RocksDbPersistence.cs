// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.ExceptionServices;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence.TrieNodeLog;

namespace Nethermind.State.Flat.Persistence;

public class RocksDbPersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, ITrieNodeLog trieNodeLog, IFlatDbConfig? config = null, IProcessExitSource? exitSource = null) : IPersistence, IDisposable
{
    private static readonly FlatDbColumns[] IngestColumns =
    [
        FlatDbColumns.Account,
        FlatDbColumns.Storage,
        FlatDbColumns.StateTopNodes,
        FlatDbColumns.StateNodes,
        FlatDbColumns.StorageNodes,
        FlatDbColumns.FallbackNodes,
    ];

    /// <summary>Total budget for the L0 backpressure wait across all ingest columns.</summary>
    /// <remarks>Bounded so a graceful shutdown is not held for minutes when compaction is behind.</remarks>
    private static readonly TimeSpan IngestBackpressureBudget = TimeSpan.FromSeconds(30);

    private readonly WriteBufferAdjuster _adjuster = new(db, config?.PersistenceWriteBufferFloor ?? WriteBufferAdjuster.DefaultWriteBufferFloor);
    private int _layoutPersisted = BasePersistence.ValidateLayoutReturnFlag(db, FlatLayout.Flat);
    private readonly bool _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), logManager.GetClassLogger<RocksDbPersistence>());
    private readonly PrefetchSampling _prefetchSampling = new();
    private readonly ILogger _logger = logManager.GetClassLogger<RocksDbPersistence>();
    private readonly CancellationToken _exitToken = exitSource?.Token ?? CancellationToken.None;

    // A pending ingest marker means a previous run crashed between the first ingest and the pointer advance; it must
    // be rolled forward (and any orphaned staging files swept) whenever the store supports ingestion, regardless of
    // whether SST ingestion is enabled *now* - otherwise a restart with the flag back off leaves the ingested columns
    // live while the pointer stays behind, i.e. a torn flat base. Recovery therefore runs unconditionally; the flag
    // only gates whether new persists take the ingest write path.
    private readonly string? _stagingDir = RecoverInterruptedIngest(db, logManager);
    private readonly bool _useSstIngestion = ResolveSstIngestion(db, trieNodeLog, config, logManager);

    // Gates new reader snapshots out of the ingest commit window (per-CF ingests + pointer write), which is
    // not a single RocksDB sequence number the way a normal WriteBatch commit is.
    private readonly ReaderWriterLockSlim _ingestGate = new();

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
        if (_stagingDir is not null && Directory.Exists(_stagingDir))
        {
            try
            {
                Directory.Delete(_stagingDir, recursive: true);
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"Failed to delete SST ingest staging directory '{_stagingDir}' during Clear. {e}");
            }
        }
    }

    public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
    {
        ITrieNodeLog.IView view = OpenGatedView(flags);
        try
        {
            BaseTriePersistence.Reader trieReader = new(
                view.GetColumn(FlatDbColumns.StateTopNodes),
                view.GetColumn(FlatDbColumns.StateNodes),
                view.GetColumn(FlatDbColumns.StorageNodes),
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
                view
            );
        }
        catch
        {
            view.Dispose();
            throw;
        }
    }

    private ITrieNodeLog.IView OpenGatedView(ReaderFlags flags)
    {
        if (!_useSstIngestion) return trieNodeLog.OpenView(db, flags);

        _ingestGate.EnterReadLock();
        try
        {
            return trieNodeLog.OpenView(db, flags);
        }
        finally
        {
            _ingestGate.ExitReadLock();
        }
    }

    private IColumnDbSnapshot<FlatDbColumns> CreateGatedSnapshot()
    {
        if (!_useSstIngestion) return db.CreateSnapshot();

        _ingestGate.EnterReadLock();
        try
        {
            return db.CreateSnapshot();
        }
        finally
        {
            _ingestGate.ExitReadLock();
        }
    }

    private IPersistence.IWriteBatch CreateIngestWriteBatch(IColumnDbSnapshot<FlatDbColumns> dbSnap, StateId to, WriteFlags flags)
    {
        ISstIngestWriteBatch[] batches = new ISstIngestWriteBatch[IngestColumns.Length];
        for (int i = 0; i < IngestColumns.Length; i++)
            batches[i] = ((ISstIngestible)db.GetColumnDb(IngestColumns[i])).StartSstIngestBatch();

        ISstIngestWriteBatch BatchFor(FlatDbColumns column) => batches[Array.IndexOf(IngestColumns, column)];

        // Carries the metadata writes made through the batch and, at commit, the pointer advance.
        IColumnsWriteBatch<FlatDbColumns> pointerBatch = db.StartWriteBatch();

        BaseTriePersistence.WriteBatch trieWriteBatch = new(
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StorageNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.FallbackNodes),
            BatchFor(FlatDbColumns.StateTopNodes),
            BatchFor(FlatDbColumns.StateNodes),
            BatchFor(FlatDbColumns.StorageNodes),
            BatchFor(FlatDbColumns.FallbackNodes),
            flags);

        StateId toCopy = to;

        // Read by the disposer below, which runs only after the assignment.
        BasePersistence.WriteBatch<BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>, BaseTriePersistence.WriteBatch> writeBatch = null!;
        writeBatch = new(
            new BasePersistence.ToHashedWriteBatch<BaseFlatPersistence.WriteBatch>(
                new BaseFlatPersistence.WriteBatch(
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Account),
                    (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.Storage),
                    BatchFor(FlatDbColumns.Account),
                    BatchFor(FlatDbColumns.Storage),
                    flags,
                    rlpWrapSlots: _rlpWrapSlots
                )
            ),
            trieWriteBatch,
            pointerBatch.GetColumnBatch(FlatDbColumns.Metadata),
            new Reactive.AnonymousDisposable(() =>
            {
                try
                {
                    if (writeBatch.IsAborted)
                    {
                        // Nothing is staged before the commit seals the batches, and disposing them deletes their runs.
                        pointerBatch.Clear();
                        pointerBatch.Dispose();
                        return;
                    }

                    CommitIngest(batches, pointerBatch, toCopy);
                }
                finally
                {
                    foreach (ISstIngestWriteBatch batch in batches) batch.Dispose();
                    dbSnap.Dispose();
                }
            })
        );
        return writeBatch;
    }

    private void CommitIngest(ISstIngestWriteBatch[] batches, IColumnsWriteBatch<FlatDbColumns> pointerBatch, in StateId to)
    {
        WaitForIngestCompactionHeadroom(to);

        int columnsIngested = 0;
        bool markerWritten = false;
        bool pointerWritten = false;
        bool committed = false;
        try
        {
            // The marker is a single-slot redo record owned by one commit at a time. A marker left by an earlier
            // persist may already have columns live at its own target; overwriting it orphans that commit's staged
            // files and strands those columns ahead of the pointer with nothing left to roll them forward. Refuse
            // rather than replace - the marker and its files stay durable, so a restart completes that commit intact.
            if (BasePersistence.ReadIngestMarker(db.GetColumnDb(FlatDbColumns.Metadata)) is { } pendingMarker)
            {
                throw new InvalidOperationException(
                    $"Cannot persist {to}: the flat DB SST ingest to {pendingMarker.To} is still pending. Restart to roll it forward.");
            }

            List<(FlatDbColumns Column, string Name)> stagedFiles = [];
            for (int i = 0; i < batches.Length; i++)
            {
                foreach (string file in batches[i].SealToStagedFiles())
                    stagedFiles.Add((IngestColumns[i], file));
            }

            // The staged files are the marker's redo log, and roll-forward reads a missing one as move-ingested.
            // Their contents are already synced by SstFileWriter.Finish, but the directory entries naming them are
            // not: without this a power loss could drop a file the marker lists, and the reopen would advance the
            // pointer over rows nothing ever wrote. The parent is synced too because the staging directory itself is
            // new after the first ingest or a Clear(), and its own entry is not durable until then.
            if (stagedFiles.Count > 0)
            {
                DirectorySync.Fsync(_stagingDir!);
                DirectorySync.Fsync(Path.GetDirectoryName(_stagingDir)!);
            }

            // Redo marker: durable before the first ingest so a crash anywhere below rolls forward to `to`
            // on reopen; the pointer therefore never claims a state some column lacks.
            // Claimed before the batch commits: a throw inside the block below can still leave the marker durable,
            // and deleting staged files a durable marker references strands the pointer past missing data.
            markerWritten = true;
            using (IColumnsWriteBatch<FlatDbColumns> markerBatch = db.StartWriteBatch())
            {
                IWriteBatch metadata = markerBatch.GetColumnBatch(FlatDbColumns.Metadata);
                BasePersistence.SetIngestMarker(metadata, to, stagedFiles);
                if (_rlpWrapSlots)
                    BasePersistence.RecordLayoutOnFirstBatch(metadata, ref _layoutPersisted, FlatLayout.Flat);
            }
            db.SyncWal();

            _ingestGate.EnterWriteLock();
            try
            {
                try
                {
                    foreach (ISstIngestWriteBatch batch in batches)
                    {
                        batch.IngestStagedFiles();
                        columnsIngested++;
                    }

                    IWriteBatch metadata = pointerBatch.GetColumnBatch(FlatDbColumns.Metadata);
                    BasePersistence.SetCurrentState(metadata, to);
                    BasePersistence.ClearIngestMarker(metadata);
                    pointerWritten = true;
                    pointerBatch.Dispose();
                }
                catch (Exception commitFailure) when (columnsIngested > 0)
                {
                    // A later column ingest, or the pointer advance itself, threw after an earlier ingest already
                    // went live: the flat base is now torn (some columns at `to`, the pointer and the rest at
                    // `from`). Complete the commit inline, still holding the write lock, so no snapshot ever
                    // observes that torn base.
                    try
                    {
                        CompleteTornCommit(to, columnsIngested);
                    }
                    catch (Exception repairFailure)
                    {
                        // The torn base cannot be repaired in place, and releasing the gate would publish it to every
                        // later reader snapshot - a running node serving torn state is worse than a stopped one. The
                        // marker and the remaining staged files are durable, so a restart rolls this commit forward
                        // and loses nothing.
                        if (_logger.IsError)
                        {
                            _logger.Error(
                                $"Flat DB persist to {to} tore the base after {columnsIngested} of {batches.Length} column ingests and could not be completed in place. Shutting down; the pending ingest marker rolls forward on restart.",
                                new AggregateException(commitFailure, repairFailure));
                        }

                        FatalShutdown();

                        // Surface what tore the base rather than what failed to repair it; the log above carries both.
                        ExceptionDispatchInfo.Capture(commitFailure).Throw();
                    }
                }
            }
            finally
            {
                _ingestGate.ExitWriteLock();
            }

            // The committed pointer/marker WriteBatch is already visible to new snapshots; fsyncing the WAL only
            // adds durability, so it runs after releasing the gate to keep reader snapshot creation off the
            // exclusive section. A crash before this fsync leaves the redo marker on disk (its clear was not yet
            // durable) and reopen rolls the commit forward to the same `to`.
            committed = true;
            db.Flush(onlyWal: true);
        }
        catch (Exception e) when (!committed)
        {
            // Rollback is only safe while no column has been ingested; after that the already-live columns
            // cannot be un-ingested, so the marker and remaining staged files must survive for a retried
            // persist or startup recovery to roll the commit forward.
            if (columnsIngested == 0)
            {
                RollbackFailedIngest(batches, markerWritten);
            }
            else if (_logger.IsError)
            {
                _logger.Error($"Persist to {to} failed after {columnsIngested} of {batches.Length} column ingests; keeping the redo marker and staged files for roll-forward", e);
            }
            throw;
        }
        finally
        {
            if (!pointerWritten)
            {
                pointerBatch.Clear();
                pointerBatch.Dispose();
            }
        }
    }

    /// <summary>Waits, within <see cref="IngestBackpressureBudget"/>, for L0 of the ingest columns to drain before the next ingest adds to it.</summary>
    /// <remarks>
    /// Runs when a commit starts rather than after the previous one finished, so a throttled persist does not keep its
    /// already durable range resident while it waits, and outside the reader gate, so snapshot creation is not stalled
    /// behind compaction. Best-effort: a failure is logged and the persist proceeds. All columns share one deadline,
    /// because each polling up to its own cap could hold a graceful shutdown for minutes, and a shutdown request drops
    /// the remaining wait immediately.
    /// </remarks>
    private void WaitForIngestCompactionHeadroom(in StateId to)
    {
        try
        {
            using CancellationTokenSource backpressure = CancellationTokenSource.CreateLinkedTokenSource(_exitToken);
            backpressure.CancelAfter(IngestBackpressureBudget);
            foreach (FlatDbColumns column in IngestColumns)
                ((ISstIngestible)db.GetColumnDb(column)).WaitForIngestCompactionHeadroom(backpressure.Token);
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Ingest compaction backpressure before persisting {to} failed; continuing without compaction headroom. {e}");
        }
    }

    public void Dispose() => _ingestGate.Dispose();

    /// <summary>Finishes a commit that tore the flat base, the way startup recovery would.</summary>
    /// <remarks>
    /// Re-ingests the staged files the failed and remaining columns still have (move-ingest consumed the rest) and
    /// advances the pointer. Called while the reader gate is held, so the torn base is never observable.
    /// </remarks>
    private void CompleteTornCommit(in StateId to, int columnsIngested)
    {
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        if (BasePersistence.ReadIngestMarker(metadata) is { } pending)
        {
            RollForwardPendingIngest(db, _stagingDir!, pending, _logger);
        }
        else if (BasePersistence.ReadCurrentState(metadata) != to)
        {
            // Neither a marker to roll forward nor a pointer at `to`: nothing is left to carry the live columns
            // forward, so the base cannot be made whole here.
            throw new InvalidOperationException(
                $"The flat DB SST ingest marker for {to} is gone after {columnsIngested} column ingest(s)");
        }

        // Marker cleared and pointer already at `to`: the commit did complete and only reporting it failed.
    }

    /// <summary>Stops the process when the flat base is torn and cannot be repaired in place.</summary>
    /// <remarks>
    /// Mirrors <c>DbOnTheRocks.FatalShutdown</c>: the torn columns are already visible to reader snapshots and only a
    /// reopen, which rolls the pending ingest marker forward, can make the base whole again. Overridden in tests,
    /// which cannot survive a process exit.
    /// </remarks>
    protected virtual void FatalShutdown() => Environment.Exit(ExitCodes.DbCorruption);

    private void RollbackFailedIngest(ISstIngestWriteBatch[] batches, bool markerWritten)
    {
        try
        {
            // Only this commit's own marker may be cleared, and it must be gone before its staged files are deleted:
            // a marker surviving its files would roll the pointer forward past missing data on the next open.
            if (markerWritten)
            {
                using (IColumnsWriteBatch<FlatDbColumns> batch = db.StartWriteBatch())
                    BasePersistence.ClearIngestMarker(batch.GetColumnBatch(FlatDbColumns.Metadata));
                db.SyncWal();
            }
        }
        catch (Exception e)
        {
            // The marker outlives this persist and `CommitIngest` refuses to start while one is pending, so the node
            // would keep processing blocks it can never persist. The staged files stay, so a restart loses nothing.
            if (_logger.IsError) _logger.Error("Failed to clear the SST ingest marker after a failed persist; shutting down, the staged files roll forward on restart", e);
            FatalShutdown();
            return;
        }

        foreach (ISstIngestWriteBatch batch in batches)
            batch.DeleteStagedFiles();
    }

    /// <summary>
    /// Startup recovery for the SST-ingest persist path. A pending marker means the process died between the
    /// first ingest and the pointer advance: re-ingest the staged files that remain (move-ingest consumed the
    /// rest) and complete the pointer write. Without a marker, leftover staged files are orphans and are removed.
    /// </summary>
    /// <returns>The staging directory, or <see langword="null"/> when the store does not support SST ingestion.</returns>
    private static string? RecoverInterruptedIngest(IColumnsDb<FlatDbColumns> db, ILogManager logManager)
    {
        if (db.GetColumnDb(FlatDbColumns.Account) is not ISstIngestible ingestible) return null;

        ILogger logger = logManager.GetClassLogger<RocksDbPersistence>();
        string stagingDir = ingestible.IngestStagingDir;

        if (BasePersistence.ReadIngestMarker(db.GetColumnDb(FlatDbColumns.Metadata)) is { } pending)
            RollForwardPendingIngest(db, stagingDir, pending, logger);

        if (Directory.Exists(stagingDir))
        {
            string[] orphans = Directory.GetFiles(stagingDir);
            int deleted = 0;
            foreach (string orphan in orphans)
            {
                try
                {
                    File.Delete(orphan);
                    deleted++;
                }
                catch (Exception e)
                {
                    if (logger.IsDebug) logger.Debug($"Failed to delete orphaned SST staging file '{orphan}'; it will be retried on the next startup sweep. {e}");
                }
            }
            if (deleted > 0 && logger.IsInfo)
                logger.Info($"Deleted {deleted} orphaned SST staging file(s) from {stagingDir}");
        }

        return stagingDir;
    }

    /// <summary>Whether new persists take the SST ingest write path.</summary>
    /// <remarks>
    /// Readers consult the trie node log before RocksDB and the log merges its generations later through ordinary writes,
    /// so a node the log still holds would shadow, then overwrite, a newer ingested one; the two are therefore exclusive.
    /// </remarks>
    private static bool ResolveSstIngestion(IColumnsDb<FlatDbColumns> db, ITrieNodeLog trieNodeLog, IFlatDbConfig? config, ILogManager logManager)
    {
        if (config?.PersistViaSstIngestion != true || db.GetColumnDb(FlatDbColumns.Account) is not ISstIngestible) return false;
        if (trieNodeLog is NullTrieNodeLog) return true;

        ILogger logger = logManager.GetClassLogger<RocksDbPersistence>();
        if (logger.IsWarn) logger.Warn($"{nameof(IFlatDbConfig.PersistViaSstIngestion)} is ignored while {nameof(IFlatDbConfig.TrieNodeLogEnabled)} is set; persisting through write batches.");
        return false;
    }

    /// <summary>Completes a pending SST-ingest commit: re-ingests every column that is not live yet and advances the pointer.</summary>
    /// <remarks>
    /// Each column is ingested by a single atomic <c>IngestExternalFiles</c> call, and move-ingest unlinks the sources
    /// only after that call succeeds. The staging directory is fsynced before the marker, so a listed file can only be
    /// absent because its column went live. A column with any file absent is therefore skipped as a whole, and its
    /// remaining files are deleted: they are sources whose unlink failed after a successful ingest, so their rows are
    /// already applied. A column with every file present is re-ingested as the same set in the same order, which gives
    /// the same result whether or not it already went live.
    /// </remarks>
    private static void RollForwardPendingIngest(IColumnsDb<FlatDbColumns> db, string stagingDir, (StateId To, (FlatDbColumns Column, string Name)[] Files) pending, ILogger logger)
    {
        Dictionary<FlatDbColumns, List<string>> byColumn = [];
        HashSet<FlatDbColumns> liveColumns = [];
        foreach ((FlatDbColumns column, string name) in pending.Files)
        {
            if (!Enum.IsDefined(column) || column == FlatDbColumns.Metadata)
                throw new InvalidOperationException($"Flat DB SST ingest marker records unrecognized column {(int)column} for staged file '{name}'");

            string path = Path.Combine(stagingDir, name);
            if (!File.Exists(path))
            {
                liveColumns.Add(column);
                continue;
            }

            if (!byColumn.TryGetValue(column, out List<string>? files)) byColumn[column] = files = [];
            files.Add(path);
        }

        int reingested = 0;
        foreach ((FlatDbColumns column, List<string> files) in byColumn)
        {
            if (liveColumns.Contains(column))
            {
                DeleteLeftoverStagedFiles(files, logger);
                continue;
            }

            ((ISstIngestible)db.GetColumnDb(column)).IngestStagedFiles(files);
            reingested += files.Count;
        }

        using (IColumnsWriteBatch<FlatDbColumns> batch = db.StartWriteBatch())
        {
            IWriteBatch metadata = batch.GetColumnBatch(FlatDbColumns.Metadata);
            BasePersistence.SetCurrentState(metadata, pending.To);
            BasePersistence.ClearIngestMarker(metadata);
        }
        db.SyncWal();

        if (logger.IsInfo)
            logger.Info($"Rolled interrupted flat DB persist forward to {pending.To}: re-ingested {reingested} of {pending.Files.Length} staged SST file(s)");
    }

    private static void DeleteLeftoverStagedFiles(List<string> files, ILogger logger)
    {
        foreach (string file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e)
            {
                if (logger.IsDebug) logger.Debug($"Failed to delete leftover staged SST file '{file}' of an already ingested column; it will be swept on next startup. {e}");
            }
        }
    }


    public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags)
    {
        // Sync and import batches scan the trie columns for range deletes, so the log is merged into RocksDB before
        // the snapshot they scan is taken, and they bypass it.
        bool bypass = from == StateId.Sync || to == StateId.Sync || flags.HasFlag(WriteFlags.DisableWAL);
        if (bypass) trieNodeLog.Drain();

        // Gated like a reader's: the batch decides its tombstones by scanning this snapshot, so one taken inside
        // an ingest window would delete against a base whose columns are at different states.
        IColumnDbSnapshot<FlatDbColumns> dbSnap = CreateGatedSnapshot();
        StateId currentState = BasePersistence.ReadCurrentState(dbSnap.GetColumn(FlatDbColumns.Metadata));
        if (from != StateId.Sync && to != StateId.Sync && currentState != from)
        {
            dbSnap.Dispose();
            throw new InvalidOperationException($"Attempted to apply snapshot on top of wrong state. Snapshot from: {from}, Db state: {currentState}");
        }

        if (_useSstIngestion && !bypass && from != to)
        {
            return CreateIngestWriteBatch(dbSnap, to, flags);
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

        IWriteBatch accountBatch = _adjuster.Wrap(batch, FlatDbColumns.Account, flags);
        IWriteBatch storageBatch = _adjuster.Wrap(batch, FlatDbColumns.Storage, flags);
        IWriteBatch stateTopNodesBatch = logBatch.Wrap(FlatDbColumns.StateTopNodes, _adjuster.Wrap(batch, FlatDbColumns.StateTopNodes, flags));
        IWriteBatch stateNodesBatch = logBatch.Wrap(FlatDbColumns.StateNodes, _adjuster.Wrap(batch, FlatDbColumns.StateNodes, flags));
        IWriteBatch storageNodesBatch = logBatch.Wrap(FlatDbColumns.StorageNodes, _adjuster.Wrap(batch, FlatDbColumns.StorageNodes, flags));
        IWriteBatch fallbackNodesBatch = logBatch.Wrap(FlatDbColumns.FallbackNodes, _adjuster.Wrap(batch, FlatDbColumns.FallbackNodes, flags));

        BaseTriePersistence.WriteBatch trieWriteBatch = new(
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateTopNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StateNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.StorageNodes),
            (ISortedKeyValueStore)dbSnap.GetColumn(FlatDbColumns.FallbackNodes),
            stateTopNodesBatch,
            stateNodesBatch,
            storageNodesBatch,
            fallbackNodesBatch,
            flags);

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
                        BasePersistence.RecordLayoutOnFirstBatch(batch.GetColumnBatch(FlatDbColumns.Metadata), ref _layoutPersisted, FlatLayout.Flat);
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

}
