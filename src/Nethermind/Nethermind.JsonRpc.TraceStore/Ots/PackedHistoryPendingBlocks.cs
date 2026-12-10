// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Stages validated execution memberships for checkpointing before state becomes recoverable.</summary>
/// <remarks>Contains only addresses and transaction positions, not call trees or execution inputs/outputs.</remarks>
internal sealed class PackedHistoryPendingBlocks : IDisposable
{
    internal const string DbName = "OtsPackedHistoryTail";
    // Leave room for a 500-MiB cohort of sparse records plus retained forks and an 8192-block processing branch.
    internal const int MaxBlocks = 131_072;
    private const long MaxBytes = 1024L * 1024 * 1024;
    private const int HeaderSize = 116;
    private const int MaxPositions = 2_000_000;
    private const int MaxRecordBytes = 128 * 1024 * 1024;
    private static readonly byte[] SchemaKey = "pk64-tail/v2/schema"u8.ToArray();
    private static readonly byte[] ManifestKey = "pk64-tail/v2/manifest"u8.ToArray();
    private readonly IDb _db;
    private readonly int _anchorTo;
    private readonly bool _buffered;
    private readonly long _maxBytes;
    private readonly int _maxBlocks;
    private readonly Dictionary<Hash256, byte[]> _ram = [];
    private readonly Dictionary<Hash256, (int Number, int Bytes)> _durable = [];
    internal long Checkpoints { get; private set; }
    private readonly Dictionary<Hash256, (int Number, int Bytes)> _entries = [];
    private const int MaxCacheBytes = 64 * 1024 * 1024;
    private const int MaxCacheRecords = 256;
    private readonly Dictionary<Hash256, CachedRecord> _cache = [];
    private readonly Queue<Hash256> _cacheOrder = [];
    private readonly Dictionary<Hash256, byte[]> _verified = [];
    private long _cacheBytes;
    private long _bytes, _ramBytes, _durableBytes;
    internal int Count => _entries.Count;
    internal long Bytes => _bytes;
    internal long UncheckpointedBytes => _ramBytes;
    internal int UncheckpointedRecords => _ram.Count;
    internal long DurableBytes => _durableBytes;
    internal int DurableRecords => _durable.Count;
    internal bool UnderPressure => _entries.Count >= Math.Max(1, _maxBlocks * 3 / 4) || _bytes >= _maxBytes * 3 / 4;
    internal int RecordBytes(Hash256 hash) => _entries.TryGetValue(hash, out (int Number, int Bytes) entry) ? entry.Bytes
        : throw new InvalidDataException("Missing staged record size");
    private sealed record CachedRecord(byte[] Bytes)
    {
        internal int Count => BinaryPrimitives.ReadInt32LittleEndian(Bytes.AsSpan(76));
        internal long Cost => Bytes.Length + 128L;
    }
    private bool _poisoned, _disposed;
    internal bool IsPoisoned => _poisoned;
    internal sealed class CapacityException() : InvalidOperationException("Packed membership handoff reached its 131072-record/1-GiB encoded budget; retry after canonical draining and pruning.") { }

    internal PackedHistoryPendingBlocks(IDb db, TraceAddressIndex.Checkpoint anchor, bool buffered = false,
        long maxBytes = MaxBytes, int maxBlocks = MaxBlocks)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBlocks);
        _db = db;
        _anchorTo = anchor.To;
        _buffered = buffered;
        _maxBytes = Math.Min(maxBytes, MaxBytes);
        _maxBlocks = Math.Min(maxBlocks, MaxBlocks);
        try
        {
            Require(!db.WasRepairedOnOpen, "Pending membership database was repaired");
            Require(anchor.From >= 0 && anchor.To >= anchor.From && anchor.To < int.MaxValue, "Pending anchor bounds");
            ReadOnlySpan<byte> prefix = "PK64TAIL2"u8;
            byte[] binding = [.. prefix, .. new byte[8], .. anchor.Genesis.Bytes, .. anchor.Hash.Bytes];
            BinaryPrimitives.WriteInt32LittleEndian(binding.AsSpan(prefix.Length), anchor.From);
            BinaryPrimitives.WriteInt32LittleEndian(binding.AsSpan(prefix.Length + 4), anchor.To);
            byte[]? schema = db.Get(SchemaKey);
            if (schema is null)
            {
                using IEnumerator<byte[]> keys = db.GetAllKeys().GetEnumerator();
                Require(!keys.MoveNext(), "Cannot adopt a nonempty pending membership database");
                using IWriteBatch batch = db.StartWriteBatch();
                try { batch.Set(SchemaKey, binding); batch.Set(ManifestKey, []); }
                catch { batch.Clear(); throw; }
            }
            else
            {
                Require(schema.AsSpan().SequenceEqual(binding), "Pending membership anchor mismatch");
                byte[] manifest = db.Get(ManifestKey) ?? throw new InvalidDataException("Missing pending membership manifest");
                Require(manifest.Length % 40 == 0 && manifest.Length / 40 <= MaxBlocks, "Pending membership manifest bounds");
                for (int offset = 0; offset < manifest.Length; offset += 40)
                {
                    Hash256 hash = new(manifest.AsSpan(offset, 32));
                    int number = BinaryPrimitives.ReadInt32LittleEndian(manifest.AsSpan(offset + 32));
                    int length = BinaryPrimitives.ReadInt32LittleEndian(manifest.AsSpan(offset + 36));
                    Require(number > anchor.To && number < int.MaxValue && length >= HeaderSize + 32 && length <= MaxRecordBytes
                        && _entries.TryAdd(hash, (number, length)), "Pending membership manifest entry");
                    _bytes = checked(_bytes + length);
                }
                Require(_bytes <= MaxBytes, "Pending membership byte budget");
            }
            foreach (KeyValuePair<Hash256, (int Number, int Bytes)> entry in _entries) _durable.Add(entry.Key, entry.Value);
            _durableBytes = _bytes;
            db.SyncWal();
        }
        catch { db.Dispose(); throw; }
    }

    internal void Stage(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Pending membership write failed; reopen and validate");
        ct.ThrowIfCancellationRequested();
        Require(block.Number > (ulong)_anchorTo, "Pending membership height must follow its anchor");
        byte[] record = Encode(block, groups, ct);
        Hash256 hash = block.Hash ?? throw new InvalidDataException("Missing staged block hash");
        if (_entries.TryGetValue(hash, out (int Number, int Bytes) existing))
        {
            Require(existing.Number == (int)block.Number && (_ram.GetValueOrDefault(hash) ?? _db.Get(Key(hash))) is { } saved && saved.AsSpan().SequenceEqual(record),
                "Different validated memberships for the same block hash");
            return;
        }
        if (_entries.Count >= _maxBlocks || _bytes + record.Length > _maxBytes) throw new CapacityException();
        if (_buffered)
        {
            _ram.Add(hash, record);
            _ramBytes += record.Length;
            _entries.Add(hash, ((int)block.Number, record.Length));
            _bytes += record.Length;
        }
        else
        {
            Dictionary<Hash256, (int Number, int Bytes)> next = new(_entries) { [hash] = ((int)block.Number, record.Length) };
            Commit([(Key(hash), record)], next, ct);
            _entries.Add(hash, ((int)block.Number, record.Length));
            _bytes += record.Length;
        }
    }

    /// <summary>Checkpoints all validated forks in one batch and one throwing WAL synchronization.</summary>
    internal void Checkpoint(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Pending membership write failed; reopen and validate");
        ct.ThrowIfCancellationRequested();
        if (_ram.Count == 0) return;
        List<(byte[] Key, byte[]? Value)> writes = [with(_ram.Count)];
        foreach ((Hash256 hash, byte[] record) in _ram) writes.Add((Key(hash), record));
        Commit(writes, _entries, ct);
        _ram.Clear();
        _ramBytes = 0;
        Checkpoints++;
    }

    internal bool ContainsValidated(Block block, CancellationToken ct) => ReadRecord(block, ct) is not null;

    internal int[] FindPositions(Block block, Address address, CancellationToken ct)
    {
        CachedRecord record = ReadRecord(block, ct) ?? throw new InvalidDataException("Certified tail record disappeared");
        int lo = 0, hi = record.Count - 1;
        while (lo <= hi)
        {
            ct.ThrowIfCancellationRequested();
            int mid = lo + (hi - lo) / 2;
            int offset = HeaderSize + mid * 28;
            int compare = record.Bytes.AsSpan(offset, 20).SequenceCompareTo(address.Bytes);
            if (compare < 0) lo = mid + 1;
            else if (compare > 0) hi = mid - 1;
            else return Positions(record.Bytes, offset);
        }
        return [];
    }

    internal Dictionary<Address, HashSet<int>>? Read(Block block, CancellationToken ct)
    {
        CachedRecord? record = ReadRecord(block, ct);
        if (record is null) return null;
        Dictionary<Address, HashSet<int>> groups = [];
        for (int i = 0; i < record.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int offset = HeaderSize + i * 28;
            groups.Add(new(record.Bytes.AsSpan(offset, 20)), [.. Positions(record.Bytes, offset)]);
        }
        return groups;
    }

    private static int[] Positions(byte[] bytes, int offset)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 20));
        int[] positions = new int[count];
        int start = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 24));
        for (int i = 0; i < count; i++) positions[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(start + i * 2));
        return positions;
    }

    private CachedRecord? ReadRecord(Block block, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Pending membership write failed; reopen and validate");
        ct.ThrowIfCancellationRequested();
        Hash256 hash = block.Hash ?? throw new InvalidDataException("Missing staged block hash");
        if (!_entries.TryGetValue(hash, out (int Number, int Bytes) entry)) return null;
        bool cached = _cache.TryGetValue(hash, out CachedRecord? known);
        byte[] bytes = known?.Bytes ?? _ram.GetValueOrDefault(hash) ?? _db.Get(Key(hash)) ?? throw new InvalidDataException("Missing staged block memberships");
        Require(bytes.Length == entry.Bytes && bytes.Length >= HeaderSize + 32 && bytes.AsSpan(0, 4).SequenceEqual("PKT2"u8)
            && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) == entry.Number && (ulong)entry.Number == block.Number
            && bytes.AsSpan(8, 32).SequenceEqual(hash.Bytes) && block.ParentHash is { } parent && bytes.AsSpan(40, 32).SequenceEqual(parent.Bytes)
            && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(72)) == block.Transactions.Length,
            "Staged membership block identity mismatch");
        Span<byte> digest = stackalloc byte[32];
        if (!cached)
        {
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), digest);
            Require(digest.SequenceEqual(bytes.AsSpan(bytes.Length - 32)), "Staged membership record digest mismatch");
        }
        TracePositionRecord.HashTransactions(block, digest, ct);
        Require(digest.SequenceEqual(bytes.AsSpan(84, 32)), "Staged membership transaction digest mismatch");
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(76));
        int total = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(80));
        Require(count >= 0 && count <= MaxPositions && total >= count && total <= MaxPositions, "Staged membership count bounds");
        if (known is not null) return known;
        Require(bytes.Length == HeaderSize + 32 + count * 28 + total * 2, "Staged membership record size mismatch");
        if (_verified.TryGetValue(hash, out byte[]? verified))
            Require(verified.AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 32)), "Previously validated tail record changed");
        else
        {
            int payload = HeaderSize + count * 28, seen = 0;
            ReadOnlySpan<byte> previous = default;
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                int offset = HeaderSize + i * 28;
                ReadOnlySpan<byte> address = bytes.AsSpan(offset, 20);
                int positions = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 20));
                Require((i == 0 || previous.SequenceCompareTo(address) < 0) && positions > 0 && positions <= total - seen
                    && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 24)) == payload, "Staged membership order/bounds");
                int last = -1;
                for (int j = 0; j < positions; j++)
                {
                    int position = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(payload));
                    payload += 2;
                    Require(position > last && position < block.Transactions.Length, "Staged transaction position bounds");
                    last = position;
                }
                previous = address;
                seen += positions;
            }
            Require(seen == total && payload == bytes.Length - 32, "Staged membership trailing data/count mismatch");
            _verified.Add(hash, bytes.AsSpan(bytes.Length - 32).ToArray());
        }
        CachedRecord result = new(bytes);
        if (result.Cost <= MaxCacheBytes)
        {
            while (_cache.Count >= MaxCacheRecords || _cacheBytes + result.Cost > MaxCacheBytes)
            {
                Hash256 expired = _cacheOrder.Dequeue();
                _cacheBytes -= _cache[expired].Cost;
                _cache.Remove(expired);
            }
            _cache.Add(hash, result);
            _cacheOrder.Enqueue(hash);
            _cacheBytes += result.Cost;
        }
        return result;
    }

    internal void Prune(int through, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Pending membership write failed; reopen and validate");
        ct.ThrowIfCancellationRequested();
        bool canPrune = false;
        foreach (KeyValuePair<Hash256, (int Number, int Bytes)> entry in _entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Value.Number <= through) { canPrune = true; break; }
        }
        if (!canPrune) return;
        Dictionary<Hash256, (int Number, int Bytes)> retained = [];
        List<(byte[] Key, byte[]? Value)> deletes = [];
        foreach ((Hash256 hash, (int Number, int Bytes) entry) in _entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Number <= through)
            {
                if (_durable.ContainsKey(hash)) deletes.Add((Key(hash), null));
            }
            else retained.Add(hash, entry);
        }
        if (retained.Count != _entries.Count)
        {
            Dictionary<Hash256, (int Number, int Bytes)> durable = [];
            foreach (KeyValuePair<Hash256, (int Number, int Bytes)> entry in _durable)
                if (entry.Value.Number > through) durable.Add(entry.Key, entry.Value);
            if (deletes.Count != 0) Commit(deletes, durable, ct);
            List<Hash256> removed = [];
            foreach (Hash256 hash in _entries.Keys)
                if (!retained.ContainsKey(hash)) removed.Add(hash);
            foreach (Hash256 hash in removed)
            {
                _bytes -= _entries[hash].Bytes;
                _entries.Remove(hash);
                if (_ram.Remove(hash, out byte[]? record)) _ramBytes -= record.Length;
            }
            List<Hash256> expired = [];
            foreach (Hash256 hash in _verified.Keys)
                if (!retained.ContainsKey(hash)) expired.Add(hash);
            foreach (Hash256 hash in expired) _verified.Remove(hash);
            int cached = _cacheOrder.Count;
            for (int i = 0; i < cached; i++)
            {
                Hash256 hash = _cacheOrder.Dequeue();
                if (retained.ContainsKey(hash)) _cacheOrder.Enqueue(hash);
                else { _cacheBytes -= _cache[hash].Cost; _cache.Remove(hash); }
            }
        }
    }

    private void Commit(List<(byte[] Key, byte[]? Value)> mutations,
        Dictionary<Hash256, (int Number, int Bytes)> next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] manifest = new byte[next.Count * 40];
        int offset = 0;
        long bytes = 0;
        foreach ((Hash256 hash, (int Number, int Bytes) entry) in next)
        {
            hash.Bytes.CopyTo(manifest.AsSpan(offset));
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(offset + 32), entry.Number);
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(offset + 36), entry.Bytes);
            offset += 40;
            bytes += entry.Bytes;
        }
        try
        {
            using (IWriteBatch batch = _db.StartWriteBatch())
            {
                try
                {
                    foreach ((byte[] key, byte[]? value) in mutations) batch.Set(key, value);
                    batch.Set(ManifestKey, manifest);
                }
                catch { batch.Clear(); throw; }
            }
            _db.SyncWal();
            _durable.Clear();
            foreach ((Hash256 hash, (int Number, int Bytes) entry) in next) _durable.Add(hash, entry);
            _durableBytes = bytes;
        }
        catch { _poisoned = true; throw; }
    }

    private static byte[] Encode(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        Require(block.Hash is not null && block.ParentHash is not null && block.Number < int.MaxValue
            && block.Transactions.Length <= 65536 && groups.Count <= MaxPositions, "Pending block bounds");
        int total = 0;
        foreach (HashSet<int> positions in groups.Values)
        {
            Require(positions.Count > 0 && positions.Count <= MaxPositions - total, "Pending position budget");
            total += positions.Count;
        }
        int length = checked(HeaderSize + 32 + groups.Count * 28 + total * 2);
        Require(length <= MaxRecordBytes, "Pending record exceeds 128 MiB");
        byte[] bytes = new byte[length];
        "PKT2"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), (int)block.Number);
        block.Hash.Bytes.CopyTo(bytes.AsSpan(8));
        block.ParentHash.Bytes.CopyTo(bytes.AsSpan(40));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(72), block.Transactions.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(76), groups.Count);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(80), total);
        TracePositionRecord.HashTransactions(block, bytes.AsSpan(84, 32), ct);
        Address[] addresses = new Address[groups.Count];
        groups.Keys.CopyTo(addresses, 0);
        Array.Sort(addresses, static (a, b) => a.Bytes.SequenceCompareTo(b.Bytes));
        int offset = HeaderSize, payload = HeaderSize + groups.Count * 28;
        foreach (Address address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            HashSet<int> positions = groups[address];
            address.Bytes.CopyTo(bytes.AsSpan(offset));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + 20), positions.Count);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + 24), payload);
            offset += 28;
            int[] sorted = new int[positions.Count];
            positions.CopyTo(sorted);
            Array.Sort(sorted);
            foreach (int position in sorted)
            {
                Require(position >= 0 && position <= ushort.MaxValue && position < block.Transactions.Length, "Pending transaction position bounds");
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(payload), (ushort)position);
                payload += 2;
            }
        }
        SHA256.HashData(bytes.AsSpan(0, length - 32), bytes.AsSpan(length - 32));
        return bytes;
    }

    private static byte[] Key(Hash256 hash) => [(byte)'p', .. hash.Bytes];
    private static void Require([DoesNotReturnIf(false)] bool condition, string error) { if (!condition) throw new InvalidDataException(error); }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _db.Dispose(); }
        finally
        {
            _cache.Clear(); _cacheOrder.Clear(); _verified.Clear(); _entries.Clear(); _ram.Clear(); _durable.Clear();
            _cacheBytes = _bytes = _ramBytes = _durableBytes = 0;
        }
    }
}
