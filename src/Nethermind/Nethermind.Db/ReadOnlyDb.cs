// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;

namespace Nethermind.Db
{
    public class ReadOnlyDb(IDb wrappedDb, bool createInMemWriteStore) : IReadOnlyDb
    {
        private readonly MemDb _memDb = new();
        private readonly Lock _publishLock = new();

        /// <summary>The batch being copied into <see cref="_memDb"/>; readers check it first, so the whole batch becomes visible in one step.</summary>
        private volatile PublishedBatch? _publishing;

        public void Dispose() => _memDb.Dispose();

        public string Name { get => wrappedDb.Name; }

        public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (_publishing is { } publishing && publishing.Writes.TryGetValue(key, out (byte[]? Value, WriteFlags) published))
            {
                return published.Value ?? wrappedDb.Get(key, flags);
            }

            return _memDb.Get(key, flags) ?? wrappedDb.Get(key, flags);
        }

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (!createInMemWriteStore)
            {
                throw new InvalidOperationException($"This {nameof(ReadOnlyDb)} did not expect any writes.");
            }

            // Serialized with publication so a batch being copied cannot overwrite a write that started after it became visible.
            lock (_publishLock) _memDb.Set(key, value, flags);
        }

        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => ordered
            ? MergeOrdered(SnapshotWrites(ordered: true), wrappedDb.GetAll(ordered: true), static item => item.Key)
            : SnapshotWrites(ordered: false).Union(wrappedDb.GetAll());

        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => ordered
            ? MergeOrdered(SnapshotWrites(ordered: true).Select(static item => item.Key), wrappedDb.GetAllKeys(ordered: true), static key => key)
            : SnapshotWrites(ordered: false).Select(static item => item.Key).Union(wrappedDb.GetAllKeys());

        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => ordered
            ? GetAll(ordered: true).Select(static item => item.Value)
            : SnapshotWrites(ordered: false).Select(static item => item.Value).Union(wrappedDb.GetAllValues());

        /// <summary>
        /// Copies the in-memory writes under the publication lock, so an enumeration sees each batch either whole or not at all.
        /// Sorting happens on the private copy after the lock is released, so writers wait only for the copy.
        /// </summary>
        private KeyValuePair<byte[], byte[]>[] SnapshotWrites(bool ordered)
        {
            KeyValuePair<byte[], byte[]>[] writes;
            lock (_publishLock) writes = _memDb.GetAll().ToArray();
            if (ordered) Array.Sort(writes, static (x, y) => Bytes.BytesComparer.Compare(x.Key, y.Key));
            return writes;
        }

        /// <summary>Merges the in-memory writes and the wrapped DB in key order, the in-memory write winning a shared key as it does in <see cref="Get"/>.</summary>
        private static IEnumerable<T> MergeOrdered<T>(IEnumerable<T> written, IEnumerable<T> wrapped, Func<T, byte[]> keyOf)
        {
            using IEnumerator<T> writtenItems = written.GetEnumerator();
            using IEnumerator<T> wrappedItems = wrapped.GetEnumerator();
            bool hasWritten = writtenItems.MoveNext();
            bool hasWrapped = wrappedItems.MoveNext();
            while (hasWritten || hasWrapped)
            {
                int order = !hasWritten ? 1 : !hasWrapped ? -1 : keyOf(writtenItems.Current).AsSpan().SequenceCompareTo(keyOf(wrappedItems.Current));
                if (order > 0)
                {
                    yield return wrappedItems.Current;
                    hasWrapped = wrappedItems.MoveNext();
                    continue;
                }

                yield return writtenItems.Current;
                hasWritten = writtenItems.MoveNext();
                if (order == 0) hasWrapped = wrappedItems.MoveNext();
            }
        }

        public IWriteBatch StartWriteBatch() => this.LikeABatch();

        /// <inheritdoc/>
        /// <remarks>
        /// Buffers the writes and applies them to the in-memory store on <see cref="IAtomicWriteBatch.Commit"/>, so a batch
        /// disposed without a commit leaves nothing behind. The wrapped DB is never written.
        /// </remarks>
        public IAtomicWriteBatch StartAtomicWriteBatch()
        {
            if (!createInMemWriteStore)
            {
                throw new InvalidOperationException($"This {nameof(ReadOnlyDb)} did not expect any writes.");
            }

            return new AtomicWriteBatch(this);
        }

        private sealed class AtomicWriteBatch(ReadOnlyDb db) : IAtomicWriteBatch
        {
            // Last write per key wins; detached on commit so the published batch is never cleared under readers.
            private Dictionary<byte[], (byte[]? Value, WriteFlags Flags)>? _writes = [with(Bytes.EqualityComparer)];
            private bool _disposed;

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _writes![key.ToArray()] = (value, flags);
            }

            public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
                Set(key, value.ToArray(), flags);

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
                throw new NotSupportedException("Merging is not supported by this implementation.");

            public void Clear()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _writes!.Clear();
            }

            public void Commit()
            {
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    Dictionary<byte[], (byte[]? Value, WriteFlags Flags)> writes = _writes!;
                    _writes = null;
                    db.Publish(writes);
                }
                finally
                {
                    Dispose();
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _writes = null;
            }
        }

        private void Publish(Dictionary<byte[], (byte[]? Value, WriteFlags Flags)> batch)
        {
            lock (_publishLock)
            {
                _publishing = new PublishedBatch(batch);
                try
                {
                    // The batch holds only the last write per key, so no intermediate value of a repeated key reaches the store.
                    foreach ((byte[] key, (byte[]? value, WriteFlags flags)) in batch) _memDb.Set(key, value, flags);
                }
                finally
                {
                    _publishing = null;
                }
            }
        }

        private sealed class PublishedBatch(Dictionary<byte[], (byte[]? Value, WriteFlags Flags)> writes)
        {
            public readonly Dictionary<byte[], (byte[]? Value, WriteFlags Flags)>.AlternateLookup<ReadOnlySpan<byte>> Writes = writes.GetAlternateLookup<ReadOnlySpan<byte>>();
        }

        public IDbMeta.DbMetric GatherMetric() => wrappedDb.GatherMetric();

        public void Remove(ReadOnlySpan<byte> key) { }

        public bool KeyExists(ReadOnlySpan<byte> key) =>
            _publishing is { } publishing && publishing.Writes.TryGetValue(key, out (byte[]? Value, WriteFlags) published)
                ? published.Value is not null || wrappedDb.KeyExists(key)
                : _memDb.KeyExists(key) || wrappedDb.KeyExists(key);

        public void Flush(bool onlyWal) { }

        public void Clear() => throw new InvalidOperationException();

        public virtual void ClearTempChanges()
        {
            lock (_publishLock) _memDb.Clear();
        }

        public void PutSpan(ReadOnlySpan<byte> keyBytes, ReadOnlySpan<byte> value, WriteFlags writeFlags = WriteFlags.None)
        {
            if (!createInMemWriteStore)
            {
                throw new InvalidOperationException($"This {nameof(ReadOnlyDb)} did not expect any writes.");
            }

            byte[] copy = value.ToArray();
            lock (_publishLock) _memDb.Set(keyBytes, copy, writeFlags);
        }

        public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) { }

        public bool PreferWriteByArray => true; // Because of memdb buffer
    }
}
