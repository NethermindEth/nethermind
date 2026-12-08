// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using static Nethermind.JsonRpc.TraceStore.Ots.PackedHistoryDb;

namespace Nethermind.JsonRpc.TraceStore.Ots;

internal enum PackedHistoryLiveColumns { Meta, Packed }

/// <summary>Owns mutable, consecutively checkpointed PK64 postings beyond an immutable anchor.</summary>
internal sealed class PackedHistoryLiveIndex : IDisposable
{
    private const int MaxManifestEntries = 1_000_000;
    private const int MaxInputPositions = 2_000_000;
    private const int BatchBudget = 128 * 1024 * 1024;
    private const int UndoDepth = 128;
    private static readonly byte[] SchemaKey = "pk64-live/v1/schema"u8.ToArray();
    private static readonly byte[] CurrentKey = "pk64-live/v1/current"u8.ToArray();
    private static readonly byte[] FloorKey = "pk64-live/v1/undo-floor"u8.ToArray();
    private readonly IColumnsDb<PackedHistoryLiveColumns> _db;
    private readonly IDb _meta, _packed;
    private readonly TraceAddressIndex.Checkpoint _anchor;
    private readonly Lock _lock = new();
    private TraceAddressIndex.Checkpoint _current;
    private int _undoFloor;
    private bool _poisoned, _disposed;

    internal PackedHistoryLiveIndex(IColumnsDb<PackedHistoryLiveColumns> db, TraceAddressIndex.Checkpoint anchor)
    {
        _db = db;
        _anchor = _current = anchor;
        try
        {
            _meta = db.GetColumnDb(PackedHistoryLiveColumns.Meta);
            _packed = db.GetColumnDb(PackedHistoryLiveColumns.Packed);
            Require(anchor.From >= 0 && anchor.To >= anchor.From && anchor.To < int.MaxValue && (anchor.To != 0 || anchor.Hash == anchor.Genesis), "Live anchor bounds/genesis");
            Require(!db.WasRepairedOnOpen, "Live database was repaired");
            byte[] binding = [.. "PK64LIVE1:p4nd1enc128v32:4096:"u8, .. CheckpointBytes(anchor)];
            byte[]? schema = _meta.Get(SchemaKey);
            if (schema is null)
            {
                foreach (PackedHistoryLiveColumns column in db.ColumnKeys)
                    using (IEnumerator<byte[]> keys = db.GetColumnDb(column).GetAllKeys().GetEnumerator())
                        Require(!keys.MoveNext(), "Cannot adopt nonempty live database");
                _undoFloor = anchor.To;
                List<Mutation> initial = [new(false, SchemaKey, binding), new(false, CurrentKey, CheckpointBytes(anchor)), new(false, FloorKey, Number(anchor.To))];
                Commit(initial, anchor, CancellationToken.None);
            }
            else
            {
                Require(schema.AsSpan().SequenceEqual(binding), "Live schema/anchor mismatch");
                _current = ReadCheckpoint(Required(_meta, CurrentKey));
                Require(_current.From == anchor.From && _current.Genesis == anchor.Genesis && _current.To >= anchor.To, "Live checkpoint binding");
                byte[] floor = Required(_meta, FloorKey);
                Require(floor.Length == 4, "Live undo floor width");
                _undoFloor = BinaryPrimitives.ReadInt32LittleEndian(floor);
                Require(_undoFloor >= anchor.To && _undoFloor <= _current.To && _current.To - _undoFloor <= UndoDepth, "Live undo floor bounds");
                if (_current.To == anchor.To) Require(_current == anchor, "Live anchor checkpoint mismatch");
                else
                {
                    Require(new Hash256(Identity(_current.To).AsSpan(0, 32)) == _current.Hash, "Live terminal identity");
                    Require(new Hash256(Identity(anchor.To + 1).AsSpan(32)) == anchor.Hash, "Live first parent");
                }
                _db.SyncWal();
            }
        }
        catch { db.Dispose(); throw; }
    }

    internal TraceAddressIndex.Checkpoint Current { get { lock (_lock) { CheckUsable(); return _current; } } }
    internal TraceAddressIndex.Checkpoint? Coverage { get { lock (_lock) { CheckUsable(); return LiveCoverage(); } } }
    private TraceAddressIndex.Checkpoint? LiveCoverage() => _current.To == _anchor.To ? null : new(_anchor.To + 1, _current.To, _current.Genesis, _current.Hash);

    internal void Append(Block block, Dictionary<Address, HashSet<int>> groups, CancellationToken ct)
    {
        lock (_lock)
        {
            CheckUsable();
            ct.ThrowIfCancellationRequested();
            Require(block.Number == (ulong)_current.To + 1 && block.Number < int.MaxValue && block.ParentHash == _current.Hash && block.Hash is not null, "Live nonconsecutive block/parent");
            Require(block.Transactions.Length <= 65536 && groups.Count <= MaxInputPositions, "Live input bounds");
            int total = 0;
            foreach ((Address _, HashSet<int> positions) in groups)
            {
                Require(positions.Count > 0 && positions.Count <= MaxInputPositions - total, "Live positions bound");
                total += positions.Count;
                foreach (int position in positions)
                {
                    ct.ThrowIfCancellationRequested();
                    Require(position >= 0 && position <= ushort.MaxValue && position < block.Transactions.Length, "Live transaction position bounds");
                }
            }
            List<Mutation> pending = [];
            long budget = 0;
            byte[] touched = new byte[checked(groups.Count * 20)];
            int offset = 0;
            foreach ((Address address, HashSet<int> positions) in groups)
            {
                ct.ThrowIfCancellationRequested();
                address.Bytes.CopyTo(touched.AsSpan(offset));
                offset += 20;
                List<ulong> manifest = Manifest(address);
                List<ulong> tail = manifest.Count == 0 ? [] : new(ReadChunk(address, manifest[^1]));
                if (tail.Count != 0)
                {
                    Require(tail[^1] >> 16 <= (ulong)_current.To, "Live tail outside checkpoint");
                    if (manifest.Count > 1)
                    {
                        ulong[] previous = ReadChunk(address, manifest[^2]);
                        Require(previous[^1] < tail[0] && (previous.Length == PackedHistoryReader.ChunkCount || tail[0] - previous[0] > int.MaxValue), "Live nonmaximal tail");
                    }
                }
                int originalCount = manifest.Count;
                int[] sorted = new int[positions.Count];
                positions.CopyTo(sorted);
                Array.Sort(sorted);
                bool tailChanged = false;
                foreach (int position in sorted)
                {
                    ulong id = (block.Number << 16) | (uint)position;
                    if (tail.Count == PackedHistoryReader.ChunkCount || tail.Count > 0 && id - tail[0] > int.MaxValue)
                    {
                        if (tailChanged) Add(pending, ref budget, true, PackedKey(address, tail[0]), Encode(tail));
                        tail.Clear();
                        tailChanged = false;
                    }
                    if (tail.Count == 0)
                    {
                        Require(manifest.Count < MaxManifestEntries, "Live manifest bound");
                        manifest.Add(id);
                    }
                    tail.Add(id);
                    tailChanged = true;
                }
                Add(pending, ref budget, true, PackedKey(address, tail[0]), Encode(tail));
                if (manifest.Count != originalCount) Add(pending, ref budget, false, ManifestKey(address), ManifestBytes(manifest));
            }
            int number = (int)block.Number;
            byte[] identity = [.. block.Hash!.Bytes, .. block.ParentHash!.Bytes];
            Add(pending, ref budget, false, BlockKey((byte)'b', number), identity);
            Add(pending, ref budget, false, BlockKey((byte)'u', number), touched);
            int floor = Math.Max(_undoFloor, number - UndoDepth);
            for (int i = _undoFloor + 1; i <= floor; i++) Add(pending, ref budget, false, BlockKey((byte)'u', i), null);
            Add(pending, ref budget, false, FloorKey, Number(floor));
            TraceAddressIndex.Checkpoint next = new(_anchor.From, number, _anchor.Genesis, block.Hash!);
            Add(pending, ref budget, false, CurrentKey, CheckpointBytes(next));
            Commit(pending, next, ct);
            _undoFloor = floor;
        }
    }

    internal bool Reconcile(IBlockFinder blocks, CancellationToken ct, Func<ulong, Hash256?>? canonicalHash = null)
    {
        lock (_lock)
        {
            CheckUsable();
            ct.ThrowIfCancellationRequested();
            Func<ulong, Hash256?> resolve = canonicalHash ?? blocks.FindBlockHash;
            // A proved retained identity also proves its previously validated chain back to the anchor.
            Hash256 floorHash = _undoFloor == _anchor.To ? _anchor.Hash : new(Identity(_undoFloor).AsSpan(0, 32));
            bool ProofReady()
            {
                Require(blocks.GenesisHash == _anchor.Genesis, "Live canonical genesis changed");
                if (canonicalHash is null)
                {
                    RequireAnchor(blocks);
                    Require(resolve((ulong)_undoFloor) == floorHash, "Live reorg exceeds retained undo horizon");
                    return true;
                }
                if (blocks.Head is not { } head) return false;
                Require((ulong)_undoFloor <= head.Number, "Live reorg exceeds retained undo horizon");
                Hash256? proved = resolve((ulong)_undoFloor);
                if (proved is null) return false;
                Require(proved == floorHash, "Live reorg exceeds retained undo horizon");
                return true;
            }
            if (!ProofReady()) return false;
            bool changed = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Hash256? canonical = resolve((ulong)_current.To);
                if (canonical == _current.Hash) break;
                if (canonicalHash is not null && (blocks.Head is not { } head || canonical is null && (ulong)_current.To <= head.Number)) return changed;
                if (!ProofReady()) return changed;
                Require(_current.To > _undoFloor, "Live reorg exceeds retained undo horizon");
                int number = _current.To;
                byte[] touched = Required(_meta, BlockKey((byte)'u', number));
                Require(touched.Length % 20 == 0 && touched.Length / 20 <= MaxInputPositions, "Live undo addresses width/bound");
                List<Mutation> pending = [];
                long budget = 0;
                HashSet<Address> seen = [];
                ulong cutoff = (ulong)number << 16;
                for (int offset = 0; offset < touched.Length; offset += 20)
                {
                    ct.ThrowIfCancellationRequested();
                    Address address = new(touched.AsSpan(offset, 20));
                    Require(seen.Add(address), "Live duplicate undo address");
                    List<ulong> manifest = Manifest(address);
                    Require(manifest.Count > 0, "Live missing undo manifest");
                    Require(ReadChunk(address, manifest[^1])[^1] >= cutoff, "Live undo address has no rollback postings");
                    int oldCount = manifest.Count;
                    while (manifest.Count != 0 && manifest[^1] >= cutoff)
                    {
                        Add(pending, ref budget, true, PackedKey(address, manifest[^1]), null);
                        manifest.RemoveAt(manifest.Count - 1);
                    }
                    if (manifest.Count != 0)
                    {
                        ulong[] tail = ReadChunk(address, manifest[^1]);
                        int count = Array.BinarySearch(tail, cutoff);
                        if (count < 0) count = ~count;
                        if (count < tail.Length) Add(pending, ref budget, true, PackedKey(address, tail[0]), Encode(tail.AsSpan(0, count).ToArray()));
                    }
                    if (manifest.Count != oldCount) Add(pending, ref budget, false, ManifestKey(address), manifest.Count == 0 ? null : ManifestBytes(manifest));
                }
                Hash256 parent = new(Identity(number).AsSpan(32));
                TraceAddressIndex.Checkpoint next = number - 1 == _anchor.To ? _anchor : new(_anchor.From, number - 1, _anchor.Genesis, parent);
                Require(next.Hash == parent, "Live rollback anchor parent");
                if (next.To > _anchor.To) Require(new Hash256(Identity(next.To).AsSpan(0, 32)) == parent, "Live rollback parent identity");
                Add(pending, ref budget, false, BlockKey((byte)'u', number), null);
                Add(pending, ref budget, false, BlockKey((byte)'b', number), null);
                Add(pending, ref budget, false, CurrentKey, CheckpointBytes(next));
                Commit(pending, next, ct);
                changed = true;
            }
            _ = ProofReady();
            return changed;
        }
    }

    internal TraceAddressIndex.Candidates? Find(Address address, ulong from, ulong to, bool backwards, int pageSize, IBlockFinder blocks, CancellationToken ct)
    {
        lock (_lock)
        {
            CheckUsable();
            ct.ThrowIfCancellationRequested();
            if (!IsCanonical(blocks)) return null;
            TraceAddressIndex.Checkpoint? coverage = LiveCoverage();
            if (coverage is null || from > to || from > (ulong)coverage.To || to < (ulong)coverage.From) return null;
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
                if (blocks.FindBlockHash((ulong)numbers[i]) != hashes[i]) return null;
            }
            if (!IsCanonical(blocks)) return null;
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
    }

    private void RequireAnchor(IBlockFinder blocks) => Require(blocks.GenesisHash == _anchor.Genesis && blocks.FindBlockHash((ulong)_anchor.To) == _anchor.Hash, "Live canonical anchor changed");
    private bool IsCanonical(IBlockFinder blocks) => blocks.GenesisHash == _anchor.Genesis
        && blocks.FindBlockHash((ulong)_anchor.To) == _anchor.Hash
        && blocks.FindBlockHash((ulong)_current.To) == _current.Hash;

    private List<ulong> Manifest(Address address)
    {
        byte[]? bytes = _meta.Get(ManifestKey(address));
        if (bytes is null) return [];
        Require(bytes.Length > 0 && bytes.Length % 8 == 0 && bytes.Length / 8 <= MaxManifestEntries, "Live manifest width/bound");
        List<ulong> result = [with(bytes.Length / 8)];
        for (int i = 0; i < bytes.Length; i += 8)
        {
            ulong first = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(i));
            Require((result.Count == 0 || first > result[^1]) && first >> 16 > (ulong)_anchor.To && first >> 16 <= (ulong)_current.To, "Live manifest order/coverage");
            result.Add(first);
        }
        return result;
    }

    private ulong[] ReadChunk(Address address, ulong first)
    {
        ulong[] ids = PackedHistoryReader.Decode(Required(_packed, PackedKey(address, first)));
        Require(ids[0] == first && ids[^1] >> 16 <= (ulong)_current.To, "Live chunk base/coverage");
        return ids;
    }

    private static byte[] Encode(IReadOnlyList<ulong> ids)
    {
        Require(ids.Count is > 0 and <= PackedHistoryReader.ChunkCount, "Live chunk count");
        int[] residuals = new int[ids.Count];
        for (int i = 0; i < ids.Count; i++)
        {
            Require(ids[i] >= ids[0] && ids[i] - ids[0] <= int.MaxValue && (i == 0 || ids[i] > ids[i - 1]), "Live residual order/span");
            residuals[i] = (int)(ids[i] - ids[0]);
        }
        byte[] value = new byte[12 + PackedHistoryReader.CompressionCapacity(ids.Count)];
        BinaryPrimitives.WriteUInt64LittleEndian(value, ids[0]);
        BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(8), ids.Count);
        nuint length = LogIndexStorage.CompressionAlgorithm.Supported["p4nd1enc128v32"].Compress(residuals, (nuint)ids.Count, value.AsSpan(12));
        Require(length > 0 && length <= (nuint)(value.Length - 12 - LogIndexStorage.CompressionAlgorithm.CompressedDataOverwrite), "Live codec output length");
        return value.AsSpan(0, checked(12 + (int)length)).ToArray();
    }

    private sealed record Mutation(bool Packed, byte[] Key, byte[]? Value);
    private static void Add(List<Mutation> pending, ref long budget, bool packed, byte[] key, byte[]? value)
    {
        budget = checked(budget + key.Length + (value?.Length ?? 0) + 64);
        Require(budget <= BatchBudget, "Live batch exceeds 128 MiB");
        pending.Add(new(packed, key, value));
    }

    private void Commit(List<Mutation> pending, TraceAddressIndex.Checkpoint next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using (IColumnsWriteBatch<PackedHistoryLiveColumns> batch = _db.StartWriteBatch())
            {
                // Dispose commits; clear staged writes if constructing the native batch fails.
                try
                {
                    foreach (Mutation mutation in pending)
                        batch.GetColumnBatch(mutation.Packed ? PackedHistoryLiveColumns.Packed : PackedHistoryLiveColumns.Meta).Set(mutation.Key, mutation.Value);
                }
                catch { batch.Clear(); throw; }
            }
            _db.SyncWal();
            _current = next;
        }
        catch { _poisoned = true; throw; }
    }

    private static byte[] Required(IDb db, byte[] key) => db.Get(key) ?? throw new InvalidDataException("Missing live history data");
    private byte[] Identity(int number)
    {
        byte[] value = Required(_meta, BlockKey((byte)'b', number));
        Require(value.Length == 64, "Live identity width");
        return value;
    }
    private static byte[] BlockKey(byte kind, int number)
    {
        byte[] key = new byte[5];
        key[0] = kind;
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), number);
        return key;
    }
    private static byte[] Number(int number)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, number);
        return bytes;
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
        Require(bytes.Length == 72, "Live checkpoint width");
        int from = BinaryPrimitives.ReadInt32LittleEndian(bytes), to = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        Require(from >= 0 && to >= from && to < int.MaxValue, "Live checkpoint bounds");
        return new(from, to, new(bytes.AsSpan(8, 32)), new(bytes.AsSpan(40, 32)));
    }
    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Require(!_poisoned, "Live history write failed; reopen and validate before use");
    }
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _db.Dispose();
        }
    }
}
