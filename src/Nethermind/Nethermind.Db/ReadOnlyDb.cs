// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;

namespace Nethermind.Db
{
    public class ReadOnlyDb(IDb wrappedDb, bool createInMemWriteStore) : IReadOnlyDb
    {
        private readonly MemDb _memDb = new();

        public void Dispose() => _memDb.Dispose();

        public string Name { get => wrappedDb.Name; }

        public byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) =>
            _memDb.Get(key, flags) ?? wrappedDb.Get(key, flags);

        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (!createInMemWriteStore)
            {
                throw new InvalidOperationException($"This {nameof(ReadOnlyDb)} did not expect any writes.");
            }

            _memDb.Set(key, value, flags);
        }

        public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => ordered
            ? MergeOrdered(_memDb.GetAll(ordered: true), wrappedDb.GetAll(ordered: true), static item => item.Key)
            : _memDb.GetAll().Union(wrappedDb.GetAll());

        public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => ordered
            ? MergeOrdered(_memDb.GetAllKeys(ordered: true), wrappedDb.GetAllKeys(ordered: true), static key => key)
            : _memDb.GetAllKeys().Union(wrappedDb.GetAllKeys());

        public IEnumerable<byte[]> GetAllValues(bool ordered = false) => ordered
            ? GetAll(ordered: true).Select(static item => item.Value)
            : _memDb.GetAllValues().Union(wrappedDb.GetAllValues());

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

        public IDbMeta.DbMetric GatherMetric() => wrappedDb.GatherMetric();

        public void Remove(ReadOnlySpan<byte> key) { }

        public bool KeyExists(ReadOnlySpan<byte> key) => _memDb.KeyExists(key) || wrappedDb.KeyExists(key);

        public void Flush(bool onlyWal) { }

        public void Clear() => throw new InvalidOperationException();

        public virtual void ClearTempChanges() => _memDb.Clear();

        public void PutSpan(ReadOnlySpan<byte> keyBytes, ReadOnlySpan<byte> value, WriteFlags writeFlags = WriteFlags.None)
        {
            if (!createInMemWriteStore)
            {
                throw new InvalidOperationException($"This {nameof(ReadOnlyDb)} did not expect any writes.");
            }

            _memDb.Set(keyBytes, value.ToArray(), writeFlags);
        }

        public void DangerousReleaseMemory(in ReadOnlySpan<byte> span) { }

        public bool PreferWriteByArray => true; // Because of memdb buffer
    }
}
