// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using static Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryDb;

namespace Nethermind.JsonRpc.TraceStore.Ots;

internal enum PackedHistoryFinalizedColumns { Meta, Packed }

/// <summary>Atomically appends PK64 postings and their finalized checkpoint; never rolls back.</summary>
/// <remarks>The coordinator must prove the adopted head descends from both Current and ObservedFinality before observing newer finality or appending. All access is serialized by its lock.</remarks>
internal sealed class PackedHistoryFinalizedIndex : IDisposable
{
    private const int MaxManifestEntries = 1_000_000;
    private const int BatchBudget = 128 * 1024 * 1024;
    internal sealed class CapacityException() : InvalidOperationException("Finalized packed append exceeds its 128-MiB atomic batch budget") { }
    private static readonly byte[] SchemaKey = "pk64-finalized/v1/schema"u8.ToArray();
    private static readonly byte[] CurrentKey = "pk64-finalized/v1/current"u8.ToArray();
    private static readonly byte[] FinalityKey = "pk64-finalized/v1/observed-finality"u8.ToArray();
    private static readonly byte[] ExecutedFinalityKey = "pk64-finalized/v1/executed-finality"u8.ToArray();
    private static readonly byte[] ObservedSignalKey = "pk64-finalized/v1/observed-signal"u8.ToArray();
    private readonly IColumnsDb<PackedHistoryFinalizedColumns> _db;
    private readonly IDb _meta, _packed;
    private readonly TraceAddressIndex.Checkpoint _anchor;
    private TraceAddressIndex.Checkpoint _current;
    private TraceAddressIndex.Checkpoint _observed;
    private TraceAddressIndex.Checkpoint _executed;
    private bool _poisoned, _disposed, _hasObservedSignal;
    internal bool IsPoisoned => _poisoned;
    internal long FinalityCommits { get; private set; }

    internal PackedHistoryFinalizedIndex(IColumnsDb<PackedHistoryFinalizedColumns> db, TraceAddressIndex.Checkpoint anchor)
    {
        _db = db;
        _anchor = _current = _observed = _executed = anchor;
        try
        {
            _meta = db.GetColumnDb(PackedHistoryFinalizedColumns.Meta);
            _packed = db.GetColumnDb(PackedHistoryFinalizedColumns.Packed);
            Require(anchor.From >= 0 && anchor.To >= anchor.From && anchor.To < int.MaxValue && (anchor.To != 0 || anchor.Hash == anchor.Genesis), "Finalized anchor bounds/genesis");
            Require(!db.WasRepairedOnOpen, "Finalized database was repaired");
            byte[] binding = [.. "PK64FINALIZED1:p4nd1enc128v32:4096:"u8, .. CheckpointBytes(anchor)];
            byte[]? schema = _meta.Get(SchemaKey);
            if (schema is null)
            {
                foreach (PackedHistoryFinalizedColumns column in db.ColumnKeys)
                    using (IEnumerator<byte[]> keys = db.GetColumnDb(column).GetAllKeys().GetEnumerator())
                        Require(!keys.MoveNext(), "Cannot adopt nonempty finalized database");
                Commit([new(false, SchemaKey, binding), new(false, CurrentKey, CheckpointBytes(anchor)), new(false, FinalityKey, CheckpointBytes(anchor)), new(false, ExecutedFinalityKey, CheckpointBytes(anchor))], anchor, CancellationToken.None);
            }
            else
            {
                Require(schema.AsSpan().SequenceEqual(binding), "Finalized schema/anchor mismatch");
                _current = ReadCheckpoint(Required(_meta, CurrentKey));
                _observed = ReadCheckpoint(Required(_meta, FinalityKey));
                byte[]? signal = _meta.Get(ObservedSignalKey);
                Require(signal is null || signal.Length == 1 && signal[0] == 1, "Observed finality signal marker");
                _hasObservedSignal = signal is not null || _observed != anchor;
                _executed = _meta.Get(ExecutedFinalityKey) is { } executed ? ReadCheckpoint(executed) : _observed;
                Require(_executed.From == anchor.From && _executed.Genesis == anchor.Genesis && _executed.To >= _current.To
                    && _executed.To <= _observed.To && (_executed.To != _observed.To || _executed.Hash == _observed.Hash), "Executed finality binding");
                Require(_observed.From == anchor.From && _observed.Genesis == anchor.Genesis && _observed.To >= _current.To
                    && (_observed.To != _current.To || _observed.Hash == _current.Hash), "Finality watermark binding");
                Require(_current.From == anchor.From && _current.Genesis == anchor.Genesis && _current.To >= anchor.To, "Finalized checkpoint binding");
                if (_current.To == anchor.To) Require(_current == anchor, "Finalized anchor checkpoint mismatch");
                else
                {
                    Require(new Hash256(Identity(_current.To).AsSpan(0, 32)) == _current.Hash, "Finalized terminal identity");
                    Require(new Hash256(Identity(anchor.To + 1).AsSpan(32)) == anchor.Hash, "Finalized first parent");
                }
                _db.SyncWal();
            }
        }
        catch { db.Dispose(); throw; }
    }

    internal TraceAddressIndex.Checkpoint Current { get { CheckUsable(); return _current; } }
    internal TraceAddressIndex.Checkpoint ObservedFinality { get { CheckUsable(); return _observed; } }
    internal TraceAddressIndex.Checkpoint? Coverage => _current.To == _anchor.To ? null : new(_anchor.To + 1, _current.To, _current.Genesis, _current.Hash);

    internal bool HasObservedSignal { get { CheckUsable(); return _hasObservedSignal; } }
    internal TraceAddressIndex.Checkpoint ExecutedFinality { get { CheckUsable(); return _executed; } }

    internal void ObserveFinality(BlockHeader header, CancellationToken ct, BlockHeader? certified = null)
    {
        CheckUsable();
        Require(header.Number >= (ulong)_observed.To && header.Number < int.MaxValue && header.Hash is not null,
            "Finality regressed below its durable watermark");
        if (header.Number == (ulong)_observed.To)
            Require(header.Hash == _observed.Hash, "Finality hash changed at its durable watermark");
        certified ??= header;
        Require(certified.Number >= (ulong)_executed.To && certified.Number <= header.Number && certified.Hash is not null
            && (certified.Number != (ulong)_executed.To || certified.Hash == _executed.Hash), "Executed finality regressed or changed identity");
        if (_hasObservedSignal && header.Number == (ulong)_observed.To && certified.Number == (ulong)_executed.To) return;
        TraceAddressIndex.Checkpoint observed = new(_anchor.From, (int)header.Number, _anchor.Genesis, header.Hash);
        TraceAddressIndex.Checkpoint executed = new(_anchor.From, (int)certified.Number, _anchor.Genesis, certified.Hash);
        Commit([new(false, FinalityKey, CheckpointBytes(observed)), new(false, ExecutedFinalityKey, CheckpointBytes(executed)),
            new(false, ObservedSignalKey, [1])], _current, ct);
        FinalityCommits++;
        _hasObservedSignal = true;
        _observed = observed;
        _executed = executed;
    }

    internal void Append(Block block, Dictionary<Address, int[]> groups, CancellationToken ct) => AppendBatch([(block.Header, block.Transactions.Length, groups)], ct);

    internal void AppendBatch(IReadOnlyList<(BlockHeader Header, int TransactionCount, Dictionary<Address, int[]> Groups)> blocks, CancellationToken ct)
    {
        CheckUsable();
        ct.ThrowIfCancellationRequested();
        Require(blocks.Count > 0, "Empty finalized append batch");
        Dictionary<Address, List<ulong>> postings = [];
        List<Mutation> pending = [];
        long budget = 0;
        TraceAddressIndex.Checkpoint next = _current;
        foreach ((BlockHeader block, int transactionCount, Dictionary<Address, int[]> groups) in blocks)
        {
            ct.ThrowIfCancellationRequested();
            Require(block.Number <= (ulong)_observed.To && (block.Number < (ulong)_observed.To || block.Hash == _observed.Hash),
                "Append exceeds or contradicts observed finality");
            Require(block.Number == (ulong)next.To + 1 && block.Number < int.MaxValue && block.ParentHash == next.Hash && block.Hash is not null,
                "Finalized nonconsecutive block/parent");
            Require(transactionCount is >= 0 and <= 65536 && groups.Count <= PackedHistoryBlockTracer.MaxPositions, "Finalized input bounds");
            int total = 0;
            foreach ((Address address, int[] positions) in groups)
            {
                Require(positions.Length > 0 && positions.Length <= PackedHistoryBlockTracer.MaxPositions - total, "Finalized positions bound");
                total += positions.Length;
                if (!postings.TryGetValue(address, out List<ulong>? ids)) postings.Add(address, ids = []);
                int previous = -1;
                foreach (int position in positions)
                {
                    Require(position > previous && position <= ushort.MaxValue && position < transactionCount, "Finalized transaction position order/bounds");
                    ids.Add((block.Number << 16) | (uint)position);
                    previous = position;
                }
            }
            Add(false, BlockKey((int)block.Number), [.. block.Hash.Bytes, .. next.Hash.Bytes]);
            next = new(_anchor.From, (int)block.Number, _anchor.Genesis, block.Hash);
        }
        using ArrayPoolListRef<ulong> tail = new(PackedHistoryReader.ChunkCount);
        using ArrayPoolListRef<ulong> decoded = new(PackedHistoryReader.ChunkCount, PackedHistoryReader.ChunkCount);
        foreach ((Address address, List<ulong> ids) in postings)
        {
            ct.ThrowIfCancellationRequested();
            List<ulong> manifest = Manifest(address);
            tail.Clear();
            if (manifest.Count != 0) tail.AddRange(ReadChunk(address, manifest[^1], decoded.AsSpan()));
            if (manifest.Count > 1)
            {
                ReadOnlySpan<ulong> previous = ReadChunk(address, manifest[^2], decoded.AsSpan());
                Require(previous[^1] < tail[0] && (previous.Length == PackedHistoryReader.ChunkCount || tail[0] - previous[0] > int.MaxValue),
                    "Finalized overlapping/nonmaximal tail chunks");
            }
            int originalCount = manifest.Count;
            bool changed = false;
            foreach (ulong id in ids)
            {
                if (tail.Count == PackedHistoryReader.ChunkCount || tail.Count > 0 && id - tail[0] > int.MaxValue)
                {
                    if (changed) Add(true, PackedKey(address, tail[0]), Encode(tail.AsSpan()));
                    tail.Clear();
                    changed = false;
                }
                if (tail.Count == 0)
                {
                    Require(manifest.Count < MaxManifestEntries, "Finalized manifest bound");
                    manifest.Add(id);
                }
                tail.Add(id);
                changed = true;
            }
            Add(true, PackedKey(address, tail[0]), Encode(tail.AsSpan()));
            if (manifest.Count != originalCount) Add(false, ManifestKey(address), ManifestBytes(manifest));
        }
        Add(false, CurrentKey, CheckpointBytes(next));
        Commit(pending, next, ct);

        void Add(bool packed, byte[] key, byte[] value)
        {
            budget = checked(budget + key.Length + value.Length + 64);
            if (budget > BatchBudget) throw new CapacityException();
            pending.Add(new(packed, key, value));
        }
    }

    internal TraceAddressIndex.Candidates? Find(Address address, ulong from, ulong to, bool backwards, int pageSize, IBlockFinder blocks, CancellationToken ct)
    {
        CheckUsable();
        ct.ThrowIfCancellationRequested();
        TraceAddressIndex.Checkpoint? coverage = Coverage;
        if (coverage is null || from > to || from > (ulong)coverage.To || to < (ulong)coverage.From) return null;
        Require(blocks.GenesisHash == _anchor.Genesis && blocks.FindBlockHash((ulong)_current.To) == _current.Hash, "Finalized canonical checkpoint changed");
        ulong lower = Math.Max(from, (ulong)coverage.From) << 16;
        ulong upper = (Math.Min(to, (ulong)coverage.To) << 16) | ushort.MaxValue;
        List<ulong> manifest = Manifest(address);
        (int Block, int[] Positions)[] selected = PackedHistoryReader.SelectBlocks(Chunks(), lower, upper, backwards, pageSize, coverage, ct);
        int[] numbers = new int[selected.Length];
        int[][] positions = new int[selected.Length][];
        Hash256[] hashes = new Hash256[selected.Length];
        for (int i = 0; i < selected.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            numbers[i] = selected[i].Block;
            positions[i] = selected[i].Positions;
            hashes[i] = new(Identity(numbers[i]).AsSpan(0, 32));
            Require(blocks.FindBlockHash((ulong)numbers[i]) == hashes[i], "Finalized candidate identity changed");
        }
        return new(coverage, numbers, hashes, _anchor.Hash, positions);

        IEnumerable<ulong[]> Chunks()
        {
            int start = manifest.BinarySearch(backwards ? upper : lower);
            if (start < 0) start = ~start - 1;
            if (!backwards) start = Math.Max(0, start);
            for (int i = start; i >= 0 && i < manifest.Count; i += backwards ? -1 : 1)
            {
                ct.ThrowIfCancellationRequested();
                if (!backwards && manifest[i] > upper) yield break;
                yield return ReadChunk(address, manifest[i]);
                if (backwards && manifest[i] <= lower) yield break;
            }
        }
    }

    private List<ulong> Manifest(Address address)
    {
        byte[]? bytes = _meta.Get(ManifestKey(address));
        if (bytes is null) return [];
        Require(bytes.Length > 0 && bytes.Length % 8 == 0 && bytes.Length / 8 <= MaxManifestEntries, "Finalized manifest width/bound");
        List<ulong> result = [with(bytes.Length / 8)];
        for (int i = 0; i < bytes.Length; i += 8)
        {
            ulong first = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(i));
            Require((result.Count == 0 || first > result[^1]) && first >> 16 > (ulong)_anchor.To && first >> 16 <= (ulong)_current.To, "Finalized manifest order/coverage");
            result.Add(first);
        }
        return result;
    }

    private ulong[] ReadChunk(Address address, ulong first)
    {
        ulong[] ids = PackedHistoryReader.Decode(Required(_packed, PackedKey(address, first)));
        Require(ids[0] == first && ids[^1] >> 16 <= (ulong)_current.To, "Finalized chunk base/coverage");
        return ids;
    }

    private ReadOnlySpan<ulong> ReadChunk(Address address, ulong first, Span<ulong> destination)
    {
        int count = PackedHistoryReader.Decode(Required(_packed, PackedKey(address, first)), destination);
        ReadOnlySpan<ulong> ids = destination[..count];
        Require(ids[0] == first && ids[^1] >> 16 <= (ulong)_current.To, "Finalized chunk base/coverage");
        return ids;
    }

    private static byte[] Encode(ReadOnlySpan<ulong> ids)
    {
        Require(ids.Length is > 0 and <= PackedHistoryReader.ChunkCount, "Finalized chunk count");
        using ArrayPoolListRef<int> residuals = new(ids.Length, ids.Length);
        for (int i = 0; i < ids.Length; i++)
        {
            Require(ids[i] >= ids[0] && ids[i] - ids[0] <= int.MaxValue && (i == 0 || ids[i] > ids[i - 1]), "Finalized residual order/span");
            residuals[i] = (int)(ids[i] - ids[0]);
        }
        int capacity = 12 + PackedHistoryReader.CompressionCapacity(ids.Length);
        using ArrayPoolListRef<byte> value = new(capacity, capacity);
        Span<byte> encoded = value.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(encoded, ids[0]);
        BinaryPrimitives.WriteInt32LittleEndian(encoded[8..], ids.Length);
        nuint length = LogIndexStorage.CompressionAlgorithm.Supported["p4nd1enc128v32"].Compress(residuals.AsSpan(), (nuint)ids.Length, encoded[12..]);
        Require(length > 0 && length <= (nuint)(encoded.Length - 12 - LogIndexStorage.CompressionAlgorithm.CompressedDataOverwrite), "Finalized codec output length");
        return encoded[..checked(12 + (int)length)].ToArray();
    }

    private sealed record Mutation(bool Packed, byte[] Key, byte[] Value);
    private void Commit(List<Mutation> pending, TraceAddressIndex.Checkpoint next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using (IColumnsWriteBatch<PackedHistoryFinalizedColumns> batch = _db.StartWriteBatch())
            {
                try
                {
                    foreach (Mutation mutation in pending)
                        batch.GetColumnBatch(mutation.Packed ? PackedHistoryFinalizedColumns.Packed : PackedHistoryFinalizedColumns.Meta).Set(mutation.Key, mutation.Value);
                }
                catch { batch.Clear(); throw; }
            }
            _db.SyncWal();
            _current = next;
        }
        catch { _poisoned = true; throw; }
    }

    private static byte[] Required(IDb db, byte[] key) => db.Get(key) ?? throw new InvalidDataException("Missing finalized history data");
    private byte[] Identity(int number)
    {
        byte[] value = Required(_meta, BlockKey(number));
        Require(value.Length == 64, "Finalized identity width");
        return value;
    }
    private static byte[] BlockKey(int number)
    {
        byte[] key = new byte[5];
        key[0] = (byte)'b';
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), number);
        return key;
    }
    private static byte[] ManifestKey(Address address) => [(byte)'a', .. address.Bytes];
    private static byte[] PackedKey(Address address, ulong first)
    {
        byte[] key = new byte[28];
        address.Bytes.CopyTo(key);
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(20), first);
        return key;
    }
    private static byte[] ManifestBytes(List<ulong> manifest)
    {
        byte[] bytes = new byte[manifest.Count * 8];
        for (int i = 0; i < manifest.Count; i++) BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(i * 8), manifest[i]);
        return bytes;
    }
    private static byte[] CheckpointBytes(TraceAddressIndex.Checkpoint checkpoint)
    {
        byte[] bytes = new byte[72];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, checkpoint.From);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), checkpoint.To);
        checkpoint.Genesis.Bytes.CopyTo(bytes.AsSpan(8));
        checkpoint.Hash.Bytes.CopyTo(bytes.AsSpan(40));
        return bytes;
    }
    private static TraceAddressIndex.Checkpoint ReadCheckpoint(byte[] bytes)
    {
        Require(bytes.Length == 72, "Finalized checkpoint width");
        int from = BinaryPrimitives.ReadInt32LittleEndian(bytes), to = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        Require(from >= 0 && to >= from && to < int.MaxValue, "Finalized checkpoint bounds");
        return new(from, to, new(bytes.AsSpan(8, 32)), new(bytes.AsSpan(40, 32)));
    }
    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Finalized history write failed; reopen and validate before use");
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _db.Dispose();
    }
}
