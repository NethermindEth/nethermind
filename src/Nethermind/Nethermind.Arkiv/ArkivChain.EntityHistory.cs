// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    private bool HasHistoryStamp() => _db.Get(HistoryTrackingKey) is { Length: 1 } stamp && stamp[0] == HistoryTrackingVersion;

    private void EnsureHistoryTracking(Hash256 nativeTag)
    {
        bool hasStamp = HasHistoryStamp();
        // A native head can lag managed metadata after restart over no-op blocks; a stamped non-genesis managed head
        // proves continuity without requiring the two heads to have the same tag.
        bool missingNonGenesisCoverage = nativeTag != GenesisHash && !RecordedHeadBeyondGenesis();
        bool shouldMarkFromGenesis = nativeTag != GenesisHash && (!hasStamp || missingNonGenesisCoverage);
        if (hasStamp && !missingNonGenesisCoverage) return;
        if (shouldMarkFromGenesis && !hasStamp && !missingNonGenesisCoverage && _config.EntityHistory)
        {
            // Kept before the stamp existed, with a recorded head past genesis and history on: opening only arms the
            // rebuild, and the next eligible read or change runs it (CheckUnstampedEntityHistory). What each cached
            // block result proves is checked against the headers reached by parent hash from the managed head, which
            // the block tree has only once the node runs.
            _unstampedHistoryCheck = true;
            return;
        }

        ulong? unknown = UnknownEntityHistoryFrom();
        bool markFromGenesis = shouldMarkFromGenesis && (unknown is null || unknown.Value > 1);
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            if (!hasStamp) batch.Set(HistoryTrackingKey, [HistoryTrackingVersion]);
            if (markFromGenesis) batch.Set(UnknownEntityHistoryKey, HeightValue(1));
        }
        if (markFromGenesis)
        {
            // A missing managed head is named first: with it, the setting plays no part. Only a cutoff that startup newly
            // sets or advances to 1 warns; one already at 1 is kept without a message.
            ReportEntityHistoryCutoff(unknown, 1, missingNonGenesisCoverage
                ? "the store is past genesis, but the arkiv database records no head beyond it"
                : $"the arkiv database was written without entity-history tracking (by an earlier version), and with {nameof(IArkivConfig.EntityHistory)} off it is not checked against the cached block results");
        }
    }

    /// <summary>
    /// Rebuilds, once, the archive of a database kept before the history-tracking stamp existed. What that archive holds
    /// is not trusted: an earlier version could leave behind an abandoned branch's snapshots, at heights the recorded
    /// branch never touched. So every entity-history row is removed, and the blocks from the recorded head down to 1, by
    /// the headers reached by parent hash from the managed head, are recorded again from their cached results: those
    /// below the lowest block whose cached result is missing or does not reach its header's state root (below 1, so
    /// none, when a header is missing). History stays unknown from that block. Opening such a database, with a
    /// recorded head past genesis and history on, only arms the rebuild (<see cref="EnsureHistoryTracking"/>); the next
    /// eligible read or change runs it: right before a block's intent (<see cref="AdoptHeld"/>, after the block was
    /// executed), which certifies it only once the block is adopted and recorded; right after a restored copy (in
    /// <see cref="BringHeadTo"/>); or at a registered read admitted by <see cref="TryReadAtCanonical{T}"/>; and again
    /// at each of them until one certifies it. A call that attempts no change, or is refused before it does (no known
    /// ancestry, no usable copy, no restored copy and no body for the first block to replay, a refused block), runs
    /// none; an adoption that fails or stops before it is recorded leaves its rebuild uncertified. The unknown height is
    /// written first, alone, and read back; the stamp follows in its own batch, only when the height reads back as
    /// written, and in an adoption only once the block is recorded. A rebuild interrupted at any point before the stamp
    /// (an I/O failure, a failed adoption, a stop) leaves none: it stays armed in this run, a restart arms it again, and
    /// the next eligible read or change removes the rows again and starts over. One whose height does not read back is
    /// refused (below), with no stamp either. Past entity reads are refused until a rebuild is certified.
    /// <para>
    /// The work: the old history rows are deleted (a scan of their keys), the headers walked and the cached results
    /// there are decoded, their snapshots written, and then the snapshot keys scanned once more to prune the rows at or
    /// above the unknown height and build each entity's index, in one pass. Writes go in batches of at most a few
    /// thousand rows (rows, not bytes); the index pass holds one entity's recorded heights at a time, so its memory
    /// grows with the most often changed entity, besides what each ordered scan of the database holds (an in-memory
    /// database sorts all its keys).
    /// </para>
    /// <para>
    /// What it checks of the database, in three separate steps: it issues null writes for the old history and index
    /// rows one key scan finds, and reads the first of them back (with no such row it proves no deletion, and one old
    /// index row is enough to pass); it compares consecutive keys of the later snapshot scan, for which it requests an
    /// ordered scan (fewer than two snapshot keys prove no order); and it reads back the unknown height before the stamp
    /// is written. A failed check gives one Warn and refuses past entity reads for this instance, with no stamp written;
    /// rows written before it can still be visible. The read-only overlay of <c>Init.DiagnosticMode=ReadOnlyDb</c>,
    /// which keeps every write in memory over the rows on disk, is refused that way before any work. The caller holds
    /// the execution lock.
    /// </para>
    /// </summary>
    private void CheckUnstampedEntityHistory()
    {
        if (RebuildUnstampedEntityHistory() is { } rebuilt) CertifyEntityHistory(rebuilt);
    }

    /// <summary>
    /// What a rebuild found, before it is certified: the recorded head it walked down from, and the lowest block whose
    /// history stays unknown (none when every block from 1 to that head is proven), with whether a header was missing.
    /// </summary>
    private readonly record struct RebuiltEntityHistory(ulong Head, ulong? Unproven, bool HeaderMissing);

    /// <summary>
    /// The rebuild of <see cref="CheckUnstampedEntityHistory"/> up to and including the readback of the unknown height,
    /// with no stamp written: what it found, or null when there is nothing to rebuild or the rebuild was refused.
    /// </summary>
    private RebuiltEntityHistory? RebuildUnstampedEntityHistory()
    {
        if (!_unstampedHistoryCheck) return null;
        if (_db is IReadOnlyDb)
        {
            // Its writes stay in memory over the rows on disk, so a null write removes neither an old row nor an older
            // writer's unknown-history height: nothing rebuilt over it can be certified, whatever keys it holds.
            RefuseHistoryRebuild($"it is the read-only overlay of Init.{nameof(IInitConfig.DiagnosticMode)}={nameof(DiagnosticMode.ReadOnlyDb)}, which keeps every write in memory over the rows on disk");
            return null;
        }

        (ulong head, Hash256 headHash) = Head;
        if (_logger.IsInfo) _logger.Info($"Arkiv: the arkiv database predates entity-history tracking; rebuilding the entity history of blocks 1 to {head} from the cached block results");
        if (RemoveEntityHistory() is { } removed && _db.Get(removed) is not null)
        {
            RefuseHistoryRebuild("a removed row still reads back");
            return null;
        }

        IBlockTree tree = _blockTree.Value;
        BlockHeader? cursor = tree.FindHeader(headHash, BlockTreeLookupOptions.None);
        ulong? unproven = null;
        bool headerMissing = false;
        ulong walked = 0;
        using (BoundedWriteBatch rows = new(_db))
        {
            while (true)
            {
                if (cursor is null)
                {
                    // Nothing below a missing header can be tied to the recorded branch.
                    (unproven, headerMissing) = (1, true);
                    break;
                }
                if (cursor.Number == 0) break;
                if (cursor.Hash is { } hash && TryGetCachedEntities(cursor, hash, out ArkivBlockResult result))
                {
                    // The native side reports each touched entity once per block. Rows at or above the lowest unproven
                    // block, which the walk finds last, are removed again when the indexes are built.
                    foreach (ArkivEntitySnapshot entity in result.Entities) rows.Set(EntityKey(entity.Key, cursor.Number), entity.Json ?? Tombstone);
                }
                else
                {
                    unproven = cursor.Number;
                }
                if (++walked % 100_000 == 0 && _logger.IsInfo) _logger.Info($"Arkiv: entity history rebuilt from block {head} down to block {cursor.Number}");
                if (cursor.Number == 1) break;
                cursor = ParentHeader(tree, cursor);
            }
        }
        if (!IndexEntityHistory(unproven))
        {
            RefuseHistoryRebuild("its key scan is not in strictly ascending order");
            return null;
        }

        // The height goes first, alone, and is read back before the stamp is written: the stamp certifies only a height
        // that reads back as written. A database that kept an older height would refuse reads the log calls complete,
        // or serve heights whose rows were just removed; then no stamp is written at all, so a stop at any point leaves
        // none, a later start arms the check again, and the next eligible read or change runs it.
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            batch.Set(UnknownEntityHistoryKey, unproven is { } from ? HeightValue(from) : null);
        }
        ulong? effective = UnknownEntityHistoryFrom();
        if (effective != unproven)
        {
            RefuseHistoryRebuild($"the unknown-history height it wrote does not read back: it wrote {DescribeHeight(unproven)} and reads {DescribeHeight(effective)}");
            return null;
        }
        return new RebuiltEntityHistory(head, unproven, headerMissing);
    }

    /// <summary>
    /// Writes the stamp over a rebuild whose unknown height read back as written, in its own batch, and then logs what
    /// the rebuild found: from here on, a start trusts the stamp and arms no rebuild (while a head past genesis is
    /// recorded).
    /// </summary>
    private void CertifyEntityHistory(RebuiltEntityHistory rebuilt)
    {
        using (IWriteBatch batch = _db.StartWriteBatch())
        {
            batch.Set(HistoryTrackingKey, [HistoryTrackingVersion]);
        }
        _unstampedHistoryCheck = false;
        if (rebuilt.Unproven is { } gap)
        {
            ReportEntityHistoryCutoff(null, gap, rebuilt.HeaderMissing
                ? "the arkiv database predates entity-history tracking, and a header between its recorded head and genesis is missing"
                : $"the arkiv database predates entity-history tracking, and block {gap}'s cached result is missing or does not reach its header's state root");
        }
        else if (_logger.IsInfo)
        {
            _logger.Info($"Arkiv: the entity history of blocks 1 to {rebuilt.Head} is complete: rebuilt from cached results that each reach their header's state root");
        }
    }

    /// <summary>
    /// Ends a rebuild the database cannot support without the stamp: nothing claims the archive complete, and past
    /// entity reads stay refused for this instance. A later start arms the rebuild again, and the next eligible read
    /// or change tries it.
    /// </summary>
    private void RefuseHistoryRebuild(string reason)
    {
        _historyRebuildRefused = true;
        _unstampedHistoryCheck = false;
        if (_logger.IsWarn) _logger.Warn($"Arkiv: the entity history of the arkiv database cannot be rebuilt: {reason}. Past arkiv_getEntity and arkiv_debugEntityExists reads answer -32006 while this instance runs. A reopen of the still unstamped database arms another attempt, which the next eligible read or change runs; past reads resume, to the extent certified, only if that attempt passes the rebuild's checks. Reads at the committed head are unaffected by this refusal.");
    }

    private static string DescribeHeight(ulong? height) => height is { } number ? $"block {number}" : "none";

    /// <summary>
    /// Issues a null write for every entity-history row its key scan finds, the indexes and the snapshots; whether the
    /// rows are then gone is up to the database. Returns the first such key, for the caller to read back, if any.
    /// </summary>
    private byte[]? RemoveEntityHistory()
    {
        byte[]? first = null;
        using (BoundedWriteBatch writes = new(_db))
        {
            foreach (byte[] key in KeysInRange(EntityIndexPrefix, EntityPrefix + 1))
            {
                if (key.Length is not (EntityIndexKeyLength or EntityKeyLength)) continue;
                writes.Set(key, null);
                first ??= key;
            }
        }
        return first;
    }

    /// <summary>
    /// Writes each entity's index from its snapshot rows, which key order gives grouped by entity and in block order,
    /// and removes the rows at or above <paramref name="unknownFrom"/>, whose blocks the archive does not cover. False,
    /// with the work left unfinished, when the scan is not in strictly ascending key order.
    /// </summary>
    private bool IndexEntityHistory(ulong? unknownFrom)
    {
        using BoundedWriteBatch writes = new(_db);
        byte[]? entity = null;
        byte[]? previous = null;
        List<ulong> numbers = [];
        foreach (byte[] key in KeysInRange(EntityPrefix, EntityPrefix + 1))
        {
            if (previous is not null && key.AsSpan().SequenceCompareTo(previous) <= 0) return false;
            previous = key;
            if (key.Length != EntityKeyLength) continue;
            ulong number = BinaryPrimitives.ReadUInt64BigEndian(key.AsSpan(1 + Hash256.Size));
            if (number >= unknownFrom)
            {
                writes.Set(key, null);
                continue;
            }
            ReadOnlySpan<byte> owner = key.AsSpan(1, Hash256.Size);
            if (entity is null || !owner.SequenceEqual(entity))
            {
                if (entity is not null) writes.Set(Key(EntityIndexPrefix, entity), EncodeEntityIndex(numbers));
                entity = owner.ToArray();
                numbers.Clear();
            }
            numbers.Add(number);
        }
        if (entity is not null) writes.Set(Key(EntityIndexPrefix, entity), EncodeEntityIndex(numbers));
        return true;
    }

    /// <summary>
    /// The keys whose first byte is from <paramref name="first"/> up to, not including, <paramref name="end"/>: through a
    /// range view where the database has one, otherwise by requesting all its keys in order. The order is the
    /// database's; a caller that relies on it checks it.
    /// </summary>
    private IEnumerable<byte[]> KeysInRange(byte first, int end)
    {
        if (_db is ISortedKeyValueStore sorted)
        {
            using ISortedView view = sorted.GetViewBetween([first], [(byte)end]);
            while (view.MoveNext()) yield return view.CurrentKey.ToArray();
            yield break;
        }
        foreach (byte[] key in _db.GetAllKeys(ordered: true))
        {
            if (key.Length > 0 && key[0] >= first && key[0] < end) yield return key;
        }
    }

    /// <summary>Writes through batches of at most a few thousand rows, so that a long rebuild does not hold all its writes at once.</summary>
    private sealed class BoundedWriteBatch(IDb db) : IDisposable
    {
        private const int MaxRows = 4096;
        private IWriteBatch _batch = db.StartWriteBatch();
        private int _rows;

        public void Set(ReadOnlySpan<byte> key, byte[]? value)
        {
            _batch.Set(key, value);
            if (++_rows < MaxRows) return;
            _batch.Dispose();
            _batch = db.StartWriteBatch();
            _rows = 0;
        }

        public void Dispose() => _batch.Dispose();
    }

    private EntityHistoryRepair BuildEntityHistoryRepair(Hash256 previousManagedHash, BlockHeader actualHead, IBlockTree tree)
    {
        ulong? previousUnknown = UnknownEntityHistoryFrom();
        BlockHeader? previousManaged = tree.FindHeader(previousManagedHash, BlockTreeLookupOptions.None);
        BlockHeader? common = previousManaged is null ? null : FindCommonAncestor(tree, previousManaged, actualHead);
        if (common is null)
        {
            return new EntityHistoryRepair(0, [], EarliestUnknown(previousUnknown, 1));
        }

        ulong? preservedUnknown = previousUnknown is { } previousNumber && previousNumber <= common.Number
            ? previousNumber
            : null;
        if (!_config.EntityHistory)
        {
            ulong? disabledUnknown = actualHead.Number > common.Number
                ? EarliestUnknown(preservedUnknown, NextHeight(common.Number))
                : preservedUnknown;
            return new EntityHistoryRepair(common.Number, [], disabledUnknown);
        }

        List<BlockHeader>? path = RestorePath(tree, common, actualHead);
        if (path is null)
        {
            return new EntityHistoryRepair(common.Number, [], EarliestUnknown(preservedUnknown, NextHeight(common.Number)));
        }

        List<(ulong Number, ArkivEntitySnapshot[] Entities)> suffix = [];
        ulong? missing = null;
        foreach (BlockHeader block in path)
        {
            if (block.Hash is not { } hash || !TryGetCachedEntities(block, hash, out ArkivBlockResult result))
            {
                missing = block.Number;
                break;
            }
            suffix.Add((block.Number, result.Entities));
        }

        ulong? unknown = missing is { } missingNumber
            ? EarliestUnknown(preservedUnknown, missingNumber)
            : preservedUnknown;
        return new EntityHistoryRepair(common.Number, suffix, unknown);
    }

    private EntityHistoryRepair BuildInstalledEntityHistoryCoverage((ulong Number, Hash256 Hash) previousManaged, BlockHeader incoming)
    {
        ulong? previousUnknown = UnknownEntityHistoryFrom();
        if (previousManaged.Number == 0)
        {
            ulong? unknownFromGenesis = incoming.Number > 0 ? 1 : previousUnknown is 0 ? 0 : null;
            return new EntityHistoryRepair(0, [], unknownFromGenesis);
        }

        IBlockTree tree = _blockTree.Value;
        BlockHeader? previousManagedHeader = tree.FindHeader(previousManaged.Hash, BlockTreeLookupOptions.None);
        BlockHeader? common = previousManagedHeader is null ? null : FindCommonAncestor(tree, previousManagedHeader, incoming);
        if (common is null)
        {
            return new EntityHistoryRepair(0, [], EarliestUnknown(previousUnknown, 1));
        }

        ulong? preservedUnknown = previousUnknown is { } previousNumber && previousNumber <= common.Number
            ? previousNumber
            : null;
        ulong? unknown = incoming.Number > common.Number
            ? EarliestUnknown(preservedUnknown, NextHeight(common.Number))
            : preservedUnknown;
        return new EntityHistoryRepair(common.Number, [], unknown);
    }

    private bool TryGetCachedEntities(BlockHeader header, Hash256 hash, out ArkivBlockResult result)
    {
        result = null!;
        if (header.StateRoot is not { } expectedRoot || !TryGetResultBytes(hash, out byte[]? encoded)) return false;
        try
        {
            result = ArkivBlockResult.Decode(encoded);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
        return result.StateRoot == expectedRoot;
    }

    private static BlockHeader? FindCommonAncestor(IBlockTree tree, BlockHeader left, BlockHeader right)
    {
        while (left.Number > right.Number)
        {
            BlockHeader? parent = ParentHeader(tree, left);
            if (parent is null) return null;
            left = parent;
        }
        while (right.Number > left.Number)
        {
            BlockHeader? parent = ParentHeader(tree, right);
            if (parent is null) return null;
            right = parent;
        }
        while (left.Hash != right.Hash)
        {
            BlockHeader? leftParent = ParentHeader(tree, left);
            BlockHeader? rightParent = ParentHeader(tree, right);
            if (leftParent is null || rightParent is null) return null;
            left = leftParent;
            right = rightParent;
        }
        return left;
    }

    private static List<BlockHeader>? RestorePath(IBlockTree tree, BlockHeader common, BlockHeader actualHead)
    {
        if (actualHead.Number < common.Number) return null;
        List<BlockHeader> reverse = [];
        BlockHeader cursor = actualHead;
        while (cursor.Number > common.Number)
        {
            reverse.Add(cursor);
            BlockHeader? parent = ParentHeader(tree, cursor);
            if (parent is null) return null;
            cursor = parent;
        }
        if (cursor.Hash != common.Hash) return null;
        reverse.Reverse();
        return reverse;
    }

    private static BlockHeader? ParentHeader(IBlockTree tree, BlockHeader header) =>
        header.Number == 0 || header.ParentHash is not { } parentHash
            ? null
            : tree.FindHeader(parentHash, BlockTreeLookupOptions.None);

    private static ulong NextHeight(ulong height) => height == ulong.MaxValue ? height : height + 1;

    private static ulong EarliestUnknown(ulong? existing, ulong candidate) =>
        existing is { } value ? Math.Min(value, candidate) : candidate;

    private ulong? UnknownEntityHistoryFrom()
    {
        byte[]? encoded = _db.Get(UnknownEntityHistoryKey);
        if (encoded is null) return null;
        return encoded.Length == sizeof(ulong) ? BinaryPrimitives.ReadUInt64BigEndian(encoded) : 0;
    }

    private void ApplyEntityHistoryRepair(IWriteBatch batch, EntityHistoryRepair repair)
    {
        Dictionary<Hash256, List<(ulong Number, byte[]? Json)>> events = [];
        foreach ((ulong number, ArkivEntitySnapshot[] entities) in repair.Suffix)
        {
            foreach (ArkivEntitySnapshot entity in entities)
            {
                if (!events.TryGetValue(entity.Key, out List<(ulong Number, byte[]? Json)>? snapshots))
                {
                    snapshots = [];
                    events.Add(entity.Key, snapshots);
                }
                if (snapshots.Count > 0 && snapshots[^1].Number == number)
                    snapshots[^1] = (number, entity.Json);
                else
                    snapshots.Add((number, entity.Json));
            }
        }

        foreach (KeyValuePair<byte[], byte[]> entry in _db.GetAll())
        {
            if (entry.Key.Length != 1 + Hash256.Size || entry.Key[0] != EntityIndexPrefix) continue;
            Hash256 entity = new(entry.Key.AsSpan(1));
            int keep = EntityHistoryUpperBound(entry.Value, repair.PreserveThrough);
            if (!events.Remove(entity, out List<(ulong Number, byte[]? Json)>? snapshots) &&
                keep * sizeof(ulong) == entry.Value.Length)
                continue;

            List<ulong> numbers = DecodeEntityIndex(entry.Value[..(keep * sizeof(ulong))]);
            for (int offset = keep * sizeof(ulong); offset < entry.Value.Length; offset += sizeof(ulong))
            {
                ulong number = BinaryPrimitives.ReadUInt64BigEndian(entry.Value.AsSpan(offset));
                batch.Set(EntityKey(entity, number), null);
            }
            if (snapshots is not null)
            {
                foreach ((ulong number, byte[]? json) in snapshots)
                {
                    if (numbers.Count == 0 || numbers[^1] != number) numbers.Add(number);
                    batch.Set(EntityKey(entity, number), json ?? Tombstone);
                }
            }
            batch.Set(entry.Key, numbers.Count == 0 ? null : EncodeEntityIndex(numbers));
        }

        foreach ((Hash256 entity, List<(ulong Number, byte[]? Json)> snapshots) in events)
        {
            List<ulong> numbers = [];
            foreach ((ulong number, byte[]? json) in snapshots)
            {
                numbers.Add(number);
                batch.Set(EntityKey(entity, number), json ?? Tombstone);
            }
            batch.Set(Key(EntityIndexPrefix, entity.Bytes), EncodeEntityIndex(numbers));
        }

        batch.Set(UnknownEntityHistoryKey, repair.UnknownFrom is { } unknown ? HeightValue(unknown) : null);
    }

    private static List<ulong> DecodeEntityIndex(ReadOnlySpan<byte> index)
    {
        if (index.Length % sizeof(ulong) != 0) throw new InvalidDataException("Arkiv: entity history index is malformed");
        List<ulong> numbers = [];
        for (int offset = 0; offset < index.Length; offset += sizeof(ulong))
            numbers.Add(BinaryPrimitives.ReadUInt64BigEndian(index[offset..]));
        return numbers;
    }

    private static byte[] EncodeEntityIndex(IReadOnlyList<ulong> numbers)
    {
        byte[] encoded = new byte[numbers.Count * sizeof(ulong)];
        for (int i = 0; i < numbers.Count; i++) BinaryPrimitives.WriteUInt64BigEndian(encoded.AsSpan(i * sizeof(ulong)), numbers[i]);
        return encoded;
    }

    private static byte[] HeightValue(ulong height)
    {
        byte[] value = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(value, height);
        return value;
    }

    private void RecordEntities(IWriteBatch batch, ulong number, ArkivEntitySnapshot[] entities)
    {
        Span<byte> numberBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(numberBytes, number);
        foreach (ArkivEntitySnapshot entity in entities)
        {
            byte[] indexKey = Key(EntityIndexPrefix, entity.Key.Bytes);
            byte[] index = _db.Get(indexKey) ?? [];
            int position = EntityHistoryUpperBound(index, number);
            if (position == 0 || BinaryPrimitives.ReadUInt64BigEndian(index.AsSpan((position - 1) * 8)) != number)
            {
                byte[] grown = new byte[index.Length + 8];
                int offset = position * 8;
                index.AsSpan(0, offset).CopyTo(grown);
                numberBytes.CopyTo(grown.AsSpan(offset));
                index.AsSpan(offset).CopyTo(grown.AsSpan(offset + 8));
                batch.Set(indexKey, grown);
            }
            batch.Set(EntityKey(entity.Key, number), entity.Json ?? Tombstone);
        }
    }

    /// <summary>
    /// The entity's <c>arkiv_getEntity</c> JSON as of the end of block <paramref name="number"/>, from the archive this
    /// node keeps. <c>Found</c> is false when no block up to <paramref name="number"/> touched it.
    /// </summary>
    public (bool Found, JsonElement? Entity) EntityAt(Hash256 key, ulong number)
    {
        byte[]? index = _db.Get(Key(EntityIndexPrefix, key.Bytes));
        if (index is null) return (false, null);
        int found = EntityHistoryUpperBound(index, number) - 1;
        if (found < 0) return (false, null);
        ulong touched = BinaryPrimitives.ReadUInt64BigEndian(index.AsSpan(found * 8));
        byte[]? json = _db.Get(EntityKey(key, touched));
        if (json is null || json.AsSpan().SequenceEqual(Tombstone)) return (true, null);
        return (true, JsonDocument.Parse(json).RootElement.Clone());
    }

    internal bool IsEntityHistoryUnavailable(ulong number)
    {
        if (!_config.EntityHistory || _unstampedHistoryCheck || _historyRebuildRefused) return true;
        byte[]? encoded = _db.Get(UnknownEntityHistoryKey);
        if (encoded is null) return false;
        return encoded.Length != sizeof(ulong) || number >= BinaryPrimitives.ReadUInt64BigEndian(encoded);
    }
}
