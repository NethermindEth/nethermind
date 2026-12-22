// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    /// <summary>
    /// Marks entity history unknown from block 1 when the store is past genesis but no head past it is recorded: nothing
    /// says which of the store's blocks the archive covers.
    /// </summary>
    private void MarkUnrecordedHistory(Hash256 nativeTag)
    {
        if (nativeTag == GenesisHash || RecordedHeadBeyondGenesis()) return;
        ulong? unknown = UnknownEntityHistoryFrom();
        if (!IsNewCutoff(unknown, 1)) return;
        using (IWriteBatch batch = _db.StartWriteBatch()) batch.Set(UnknownEntityHistoryKey, HeightValue(1));
        ReportEntityHistoryCutoff(unknown, 1, "the store is past genesis, but the arkiv database records no head beyond it");
    }

    /// <summary>
    /// What a restore of the copy at <paramref name="actualHead"/> does to the archive: rows above the common ancestor of the
    /// two branches go, and the copy's own blocks are recorded again from their cached results, up to the first one missing.
    /// </summary>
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

    /// <summary>The cached result of the block <paramref name="header"/> describes, if it decodes and reaches the header's state root.</summary>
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

    /// <summary>The first block whose entity history is unknown, or null when none is; 0 for a malformed row.</summary>
    private ulong? UnknownEntityHistoryFrom()
    {
        byte[]? encoded = _db.Get(UnknownEntityHistoryKey);
        if (encoded is null) return null;
        return encoded.Length == sizeof(ulong) ? BinaryPrimitives.ReadUInt64BigEndian(encoded) : 0;
    }

    /// <summary>Writes <paramref name="repair"/>: rows above the height it preserves go, and its suffix's take their place.</summary>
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

    /// <summary>Whether the archive cannot answer for block <paramref name="number"/>: history is off, or unknown from there or before.</summary>
    internal bool IsEntityHistoryUnavailable(ulong number) =>
        !_config.EntityHistory || UnknownEntityHistoryFrom() is { } unknown && number >= unknown;
}
