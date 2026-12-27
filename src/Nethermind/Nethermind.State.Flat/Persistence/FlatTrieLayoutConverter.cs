// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Rewrites the trie columns of a <see cref="FlatLayout.Flat"/> DB from one <see cref="FlatTrieLayout"/> to one that elides
/// more: deletes storage leaves and replaces state leaves with their stubs.
/// </summary>
/// <remarks>
/// Each phase streams a node column in key order, partitioned by the first key byte in parallel, with no point read per
/// node. The columns are written directly, so it runs only at startup, before any reader or batch, with the trie node log
/// off and no migration running.
/// </remarks>
public sealed class FlatTrieLayoutConverter(IColumnsDb<FlatDbColumns> db, ILogManager logManager)
{
    private const int WritesPerBatch = 100_000;

    // Longer than any node key, so every key sorts below it.
    private static readonly byte[] AboveEveryKey = [.. Enumerable.Repeat(byte.MaxValue, 64)];

    private readonly ILogger _logger = logManager.GetClassLogger<FlatTrieLayoutConverter>();

    /// <summary>Whether a DB in <paramref name="from"/> can be rewritten to <paramref name="to"/>: only more can be elided, never restored.</summary>
    /// <remarks>The flat columns are not rewritten, so the storage key shape stays, and storage leaves are elided only with full-address keys.</remarks>
    public static bool CanConvert(FlatTrieLayout from, FlatTrieLayout to) =>
        from != to
        && from.FullAddressStorageKeys == to.FullAddressStorageKeys
        && (to.FullAddressStorageKeys || !to.ElideStorageLeaves)
        && (to.ElideStorageLeaves || !from.ElideStorageLeaves)
        && (to.ElideStateLeaves || !from.ElideStateLeaves)
        && (to.ColocatedStorageNodes || !from.ColocatedStorageNodes)
        && (to.ElideStorageLeaves || !to.ColocatedStorageNodes)
        && (to.ColocatedStateNodes || !from.ColocatedStateNodes);

    /// <summary>Rewrites the trie columns to <paramref name="to"/>, compacts the columns it changed, and records <paramref name="to"/>.</summary>
    /// <remarks>
    /// The conversion is recorded as pending until the scans and the compaction finish, so a startup after a crash or a
    /// cancellation can complete it; see <see cref="BasePersistence.ReadTrieLayoutConversion"/>.
    /// </remarks>
    public void Convert(FlatTrieLayout from, FlatTrieLayout to, CancellationToken cancellationToken = default)
    {
        if (!CanConvert(from, to)) throw new ArgumentException($"Cannot convert the flat DB trie layout from {from} to {to}.", nameof(to));
        // Refuse a DB this version cannot read before it is changed.
        _ = BasePersistence.ResolveSlotEncoding(db, (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage), _logger);
        if (_logger.IsInfo) _logger.Info($"Converting flat DB trie layout from {from} to {to}");
        long start = Stopwatch.GetTimestamp();

        cancellationToken.ThrowIfCancellationRequested();
        // Recorded first: reads in the new layout use a node still stored as it is, so a DB left half converted by a crash is
        // still consistent, only larger.
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        using (IWriteBatch batch = metadata.StartWriteBatch())
        {
            BasePersistence.WriteTrieLayout(batch, to);
            BasePersistence.WriteTrieLayoutConversion(batch, from);
        }

        metadata.FlushOrThrow();

        if (to.ElideStorageLeaves && !from.ElideStorageLeaves)
        {
            Run("storage leaves", DeleteStorageLeaves, cancellationToken,
                to.ElideStateLeaves && !from.ElideStateLeaves ? [FlatDbColumns.StorageNodes] : [FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes]);
        }

        if (to.ElideStateLeaves && !from.ElideStateLeaves)
        {
            Run("state leaves", StubStateLeaves, cancellationToken, FlatDbColumns.StateTopNodes, FlatDbColumns.StateNodes, FlatDbColumns.FallbackNodes);
        }

        if (to.ColocatedStorageNodes && !from.ColocatedStorageNodes)
        {
            Run("storage nodes moved to the storage column", MoveStorageNodes, cancellationToken,
                FlatDbColumns.StorageNodes, FlatDbColumns.FallbackNodes, FlatDbColumns.Storage);
        }

        if (to.ColocatedStateNodes && !from.ColocatedStateNodes)
        {
            Run("state nodes moved to the account column", MoveStateNodes, cancellationToken,
                FlatDbColumns.StateNodes, FlatDbColumns.FallbackNodes, FlatDbColumns.Account);
        }

        BasePersistence.WriteTrieLayoutConversion(metadata, null);
        metadata.FlushOrThrow();
        if (_logger.IsInfo) _logger.Info($"Converted flat DB trie layout to {to} in {Stopwatch.GetElapsedTime(start)}");
    }

    private void Run(string phase, Func<CancellationToken, Counts> convert, CancellationToken cancellationToken, params FlatDbColumns[] columns)
    {
        long start = Stopwatch.GetTimestamp();
        Counts counts = convert(cancellationToken);
        TimeSpan passTime = Stopwatch.GetElapsedTime(start);

        long compactStart = Stopwatch.GetTimestamp();
        foreach (FlatDbColumns column in columns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IDb columnDb = db.GetColumnDb(column);
            columnDb.FlushOrThrow();
            cancellationToken.ThrowIfCancellationRequested();
            columnDb.Compact();
        }

        if (_logger.IsInfo)
            _logger.Info($"Flat DB trie layout conversion, {phase}: {counts.Nodes:N0} nodes ({counts.Bytes:N0} bytes) scanned, " +
                $"{counts.Changed:N0} ({counts.ChangedBytes:N0} bytes) removed or stubbed, pass {passTime}, compaction {Stopwatch.GetElapsedTime(compactStart)}");
    }

    private Counts DeleteStorageLeaves(CancellationToken cancellationToken)
    {
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = DeleteLeaves(storageNodes, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedStorageNodesKeyLength, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(DeleteLeaves(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StorageFallbackPrefix], [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength, cancellationToken));
        return total;
    }

    private static Counts DeleteLeaves(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, CancellationToken cancellationToken)
    {
        Counts counts = new();
        using BatchWriter writer = new(nodes);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            if (counts.Record(rlp.Length, LeafRlp.IsRebuildableStorageLeaf(rlp))) writer.Delete(key);
        }

        return counts;
    }

    /// <remarks>Copies first and removes after, so a stopped pass leaves every node in its old column for the next start to copy again.</remarks>
    private Counts MoveStorageNodes(CancellationToken cancellationToken)
    {
        IDb storageNodes = db.GetColumnDb(FlatDbColumns.StorageNodes);
        IDb fallbackNodes = db.GetColumnDb(FlatDbColumns.FallbackNodes);
        IDb storage = db.GetColumnDb(FlatDbColumns.Storage);
        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = CopyStorageNodes(storageNodes, storage, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedStorageNodesKeyLength,
                    static (key, address) =>
                    {
                        key[..BasePersistence.StoragePrefixPortion].CopyTo(address);
                        key[(BasePersistence.StoragePrefixPortion + BaseTriePersistence.ShortenedPathLength)..].CopyTo(address[BasePersistence.StoragePrefixPortion..]);
                        return TreePath.DecodeWith8Byte(key.Slice(BasePersistence.StoragePrefixPortion, BaseTriePersistence.ShortenedPathLength));
                    }, cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(CopyStorageNodes(fallbackNodes, storage, [BaseTriePersistence.StorageFallbackPrefix], [BaseTriePersistence.StorageFallbackPrefix + 1], BaseTriePersistence.FullStorageNodesKeyLength,
            static (key, address) =>
            {
                const int pathOffset = 1 + BasePersistence.StoragePrefixPortion;
                key.Slice(1, BasePersistence.StoragePrefixPortion).CopyTo(address);
                key[(pathOffset + 32 + 1)..].CopyTo(address[BasePersistence.StoragePrefixPortion..]);
                return new TreePath(new ValueHash256(key.Slice(pathOffset, 32)), key[pathOffset + 32]);
            }, cancellationToken));

        storage.FlushOrThrow();
        RemoveRange(storageNodes, [], AboveEveryKey);
        RemoveRange(fallbackNodes, [BaseTriePersistence.StorageFallbackPrefix], [BaseTriePersistence.StorageFallbackPrefix + 1]);
        return total;
    }

    /// <remarks>Copies first and removes after, so a stopped pass leaves every node in its old column for the next start to copy again.</remarks>
    private Counts MoveStateNodes(CancellationToken cancellationToken)
    {
        IDb stateNodes = db.GetColumnDb(FlatDbColumns.StateNodes);
        IDb fallbackNodes = db.GetColumnDb(FlatDbColumns.FallbackNodes);
        IDb accounts = db.GetColumnDb(FlatDbColumns.Account);
        Counts total = new();
        Lock totalLock = new();
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = CopyStateNodes(stateNodes, accounts, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedPathLength,
                    static key => TreePath.DecodeWith8Byte(key), cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(CopyStateNodes(fallbackNodes, accounts, [BaseTriePersistence.StateFallbackPrefix], [BaseTriePersistence.StateFallbackPrefix + 1], BaseTriePersistence.FullStateNodesKeyLength,
            static key => new TreePath(new ValueHash256(key.Slice(1, 32)), key[1 + 32]), cancellationToken));

        accounts.FlushOrThrow();
        RemoveRange(stateNodes, [], AboveEveryKey);
        RemoveRange(fallbackNodes, [BaseTriePersistence.StateFallbackPrefix], [BaseTriePersistence.StateFallbackPrefix + 1]);
        return total;
    }

    private delegate TreePath DecodeStateNodeKey(ReadOnlySpan<byte> key);

    private static Counts CopyStateNodes(IDb nodes, IDb accounts, byte[] firstKey, byte[] upperKey, int keyLength, DecodeStateNodeKey decode, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Span<byte> newKey = stackalloc byte[BaseTriePersistence.ColocatedStateNodeKeyLength];
        using BatchWriter writer = new(accounts);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            counts.Record(rlp.Length, true);
            writer.Put(BaseTriePersistence.EncodeColocatedStateNodeKey(newKey, decode(key)), rlp);
        }

        return counts;
    }

    private static void RemoveRange(IDb nodes, byte[] firstKey, byte[] upperKey)
    {
        if (nodes is not IRangeRemovableKeyValueStore removable) throw new InvalidOperationException("The trie column cannot remove a key range.");
        removable.RemoveRange(firstKey, upperKey);
    }

    private delegate TreePath DecodeStorageNodeKey(ReadOnlySpan<byte> key, Span<byte> address);

    private static Counts CopyStorageNodes(IDb nodes, IDb storage, byte[] firstKey, byte[] upperKey, int keyLength, DecodeStorageNodeKey decode, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Span<byte> address = stackalloc byte[BaseFlatPersistence.AccountKeyLength];
        Span<byte> newKey = stackalloc byte[BaseTriePersistence.ColocatedStorageNodeKeyLength];
        using BatchWriter writer = new(storage);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            counts.Record(rlp.Length, true);
            TreePath path = decode(key, address);
            writer.Put(BaseTriePersistence.EncodeColocatedStorageNodeKey(newKey, address, path), rlp);
        }

        return counts;
    }

    private Counts StubStateLeaves(CancellationToken cancellationToken)
    {
        Counts total = new();
        Lock totalLock = new();
        IDb stateNodes = db.GetColumnDb(FlatDbColumns.StateNodes);
        Parallel.For(0, 256, new ParallelOptions { CancellationToken = cancellationToken },
            first =>
            {
                Counts counts = StubStateLeaves(stateNodes, [(byte)first], UpperBoundOfFirstByte((byte)first), BaseTriePersistence.ShortenedPathLength,
                    static key => TreePath.DecodeWith8Byte(key), cancellationToken);
                lock (totalLock) total.Add(counts);
            });
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.StateTopNodes), [], AboveEveryKey, BaseTriePersistence.StateNodesTopPathLength,
            static key => DecodeTopPath(key), cancellationToken));
        total.Add(StubStateLeaves(db.GetColumnDb(FlatDbColumns.FallbackNodes), [BaseTriePersistence.StateFallbackPrefix], [BaseTriePersistence.StateFallbackPrefix + 1], BaseTriePersistence.FullStateNodesKeyLength,
            static key => new TreePath(new ValueHash256(key.Slice(1, 32)), key[1 + 32]), cancellationToken));
        return total;
    }

    private delegate TreePath DecodePath(ReadOnlySpan<byte> key);

    private static Counts StubStateLeaves(IDb nodes, byte[] firstKey, byte[] upperKey, int keyLength, DecodePath decodePath, CancellationToken cancellationToken)
    {
        Counts counts = new();
        Span<byte> stub = stackalloc byte[StateLeafElision.StubLength];
        using BatchWriter writer = new(nodes);
        using ISortedView view = ((ISortedKeyValueStore)nodes).GetViewBetween(firstKey, upperKey);
        while (view.MoveNext())
        {
            ReadOnlySpan<byte> key = view.CurrentKey;
            if (key.Length != keyLength) throw new InvalidOperationException($"Unexpected trie key length {key.Length}, expected {keyLength}.");
            if ((counts.Nodes & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<byte> rlp = view.CurrentValue;
            if (!counts.Record(rlp.Length, LeafRlp.IsLeaf(rlp))) continue;

            StateLeafElision.WriteStub(decodePath(key), rlp, stub);
            counts.ChangedBytes -= stub.Length;
            writer.Put(key, stub);
        }

        return counts;
    }

    private static TreePath DecodeTopPath(ReadOnlySpan<byte> key)
    {
        Span<byte> pathBytes = stackalloc byte[32];
        pathBytes.Clear();
        key[..BaseTriePersistence.StateNodesTopPathLength].CopyTo(pathBytes);
        int length = pathBytes[BaseTriePersistence.StateNodesTopPathLength - 1] & 0x0f;
        pathBytes[BaseTriePersistence.StateNodesTopPathLength - 1] &= 0xf0;
        return new TreePath(new ValueHash256(pathBytes), length);
    }

    /// <summary>A key above every key starting with <paramref name="first"/>, below every key starting with the next byte.</summary>
    private static byte[] UpperBoundOfFirstByte(byte first) => first == byte.MaxValue ? AboveEveryKey : [(byte)(first + 1)];

    /// <summary>Writes in batches of <see cref="WritesPerBatch"/>, so a pass over a large column holds bounded memory.</summary>
    private sealed class BatchWriter(IDb db) : IDisposable
    {
        private IWriteBatch? _batch;
        private IWriteBatch Batch => _batch ??= db.StartWriteBatch();
        private int _pending;

        public void Delete(ReadOnlySpan<byte> key)
        {
            Batch.Set(key, null, WriteFlags.DisableWAL);
            Next();
        }

        public void Put(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            Batch.PutSpan(key, value, WriteFlags.DisableWAL);
            Next();
        }

        private void Next()
        {
            if (++_pending == WritesPerBatch) Flush();
        }

        private void Flush()
        {
            IWriteBatch? batch = _batch;
            _batch = null;
            _pending = 0;
            batch?.Dispose();
        }

        public void Dispose() => Flush();
    }

    private sealed class Counts
    {
        public long Nodes, Bytes, Changed, ChangedBytes;

        /// <returns><paramref name="changed"/>, after counting the node.</returns>
        public bool Record(int length, bool changed)
        {
            Nodes++;
            Bytes += length;
            if (!changed) return false;

            Changed++;
            ChangedBytes += length;
            return true;
        }

        public void Add(Counts other)
        {
            Nodes += other.Nodes;
            Bytes += other.Bytes;
            Changed += other.Changed;
            ChangedBytes += other.ChangedBytes;
        }
    }
}
