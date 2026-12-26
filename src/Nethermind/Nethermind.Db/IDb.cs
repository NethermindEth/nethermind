// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;

namespace Nethermind.Db
{
    public interface IDb : IKeyValueStoreWithBatching, IDbMeta, IDisposable
    {
        string Name { get; }
        IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false);
        IEnumerable<byte[]> GetAllKeys(bool ordered = false);
        IEnumerable<byte[]> GetAllValues(bool ordered = false);

        public IReadOnlyDb CreateReadOnly(bool createInMemWriteStore) => new ReadOnlyDb(this, createInMemWriteStore);
    }

    // Some metadata options
    public interface IDbMeta
    {
        DbMetric GatherMetric() => new();

        long EstimatedCount => 0;

        void Flush(bool onlyWal = false);

        /// <summary>Syncs the write-ahead log to durable storage, throwing on failure (<see cref="Flush"/> swallows).</summary>
        void SyncWal() => Flush(onlyWal: true);

        /// <summary>
        /// Flushes the memtable to durable storage, throwing on failure where <see cref="Flush"/> swallows. The RocksDB
        /// column store implements it for its own column family; the default serves stores whose flush cannot fail.
        /// </summary>
        void FlushOrThrow() => Flush();
        void Clear() { }
        void Compact() { }

        /// <summary>Compacts the keys in <c>[firstKeyInclusive, lastKeyExclusive)</c> down to the lowest level that holds
        /// any of them, so overwritten and removed values there stop taking disk space. Blocks until done; abort via
        /// <see cref="InterruptCompactions"/> on shutdown. The default does nothing. A decorator must forward both.</summary>
        void CompactRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive) { }

        /// <summary>Compacts only when the store's files carry at least <paramref name="deadRatio"/> tombstones per
        /// surviving put - the shape mass deletion leaves behind - so a caller can offer the space back without
        /// forcing a rewrite of healthy data. Blocks until done. Returns whether it compacted; the default
        /// declines. A decorator must forward this together with <see cref="InterruptCompactions"/>, or a shutdown
        /// during the rewrite loses its ability to abort it.</summary>
        bool CompactIfDeadWeightExceeds(double deadRatio) => false;

        /// <summary>Runs a one-shot, store-wide forced-bottommost compaction with RocksDB blob garbage collection
        /// enabled, to retire stale blob files a plain range reclaim cannot free while a surviving key still
        /// references the oldest blob file. Blocks until done. The default declines.</summary>
        /// <returns>Whether completion can be recorded, including when no blob files need reclaiming.
        /// Returns false when unsupported, interrupted, or native background errors prevent confirming completion.</returns>
        /// <remarks>Enables blob garbage collection and blob-file writing transiently for the compaction and restores
        /// the prior options afterwards, so steady-state write amplification is unchanged. Abort via
        /// <see cref="InterruptCompactions"/> on shutdown. A decorator must forward this together with
        /// <see cref="InterruptCompactions"/>, or a shutdown during the rewrite loses its ability to abort it.</remarks>
        bool CompactReclaimingBlobFiles() => false;

        /// <summary>Aborts any manual compaction in flight and refuses new ones, so a shutdown joining the thread
        /// that called <see cref="CompactIfDeadWeightExceeds"/> is not held for the rewrite's duration. Terminal
        /// and store-wide: there is no re-enable, a column store applies it to every column sharing the database,
        /// and <see cref="Compact"/> never works again for the process's life - shutdown only, never a pause.</summary>
        void InterruptCompactions() { }
        void SetWriteBuffer(long sizeBytes) { }

        /// <summary>True when this store ran RocksDB repair during the current process open, or a persisted <c>repaired.marker</c> was found.</summary>
        bool WasRepairedOnOpen => false;

        /// <summary>Clears <see cref="WasRepairedOnOpen"/> and deletes <c>repaired.marker</c>.</summary>
        void AcknowledgeRepair() { }

        readonly struct DbMetric
        {
            public long Size { get; init; }
            public long CacheSize { get; init; }
            public long IndexSize { get; init; }
            public long MemtableSize { get; init; }
            public long TotalReads { get; init; }
            public long TotalWrites { get; init; }
        }
    }
}
