// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Sync.Snap;

namespace Nethermind.State.Flat.Persistence;

internal sealed class AtomicPersistenceBatch(
    IAtomicColumnsWriteBatch<FlatDbColumns> batch,
    IColumnDbSnapshot<FlatDbColumns> snapshot,
    StateId from,
    StateId to,
    FlatLayout layout,
    bool elidedLayout,
    bool recordLayout,
    Action recordLayoutCommitted,
    IDbMeta db,
    WriteFlags flags,
    WriteBufferAdjuster adjuster,
    ILogger logger,
    SnapSstIngestion.Transaction? ingestion = null) : IDisposable
{
    private bool _disposed;

    internal void EnsureOpen() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal void Commit()
    {
        EnsureOpen();
        try
        {
            if (from != StateId.Sync && to != StateId.Sync)
                BasePersistence.SetCurrentState(batch.GetColumnBatch(FlatDbColumns.Metadata), to, flags);
            if (recordLayout)
                BasePersistence.SetLayout(batch.GetColumnBatch(FlatDbColumns.Metadata), layout, elidedLayout, flags);
            batch.Commit();
            if (!flags.HasFlag(WriteFlags.DisableWAL)) db.SyncWal();
            // After RocksDB committed, so writes of a batch that failed to commit never reach ingestion.
            ingestion?.Commit();
            if (recordLayout) recordLayoutCommitted();
        }
        finally
        {
            try
            {
                Dispose();
            }
            catch (Exception exception)
            {
                if (logger.IsError) logger.Error("Failed to release the persistence transaction.", exception);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            batch.Dispose();
        }
        finally
        {
            try
            {
                snapshot.Dispose();
            }
            finally
            {
                try
                {
                    adjuster.OnBatchDisposed();
                }
                finally
                {
                    ingestion?.Dispose();
                }
            }
        }
    }
}
