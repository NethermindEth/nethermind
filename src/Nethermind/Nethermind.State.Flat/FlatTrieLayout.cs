// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.State.Flat;

/// <summary>Which trie nodes a <see cref="FlatLayout.Flat"/> DB leaves out of its trie columns and rebuilds from its flat columns on read.</summary>
/// <remarks>
/// The trie columns of a DB hold only what its layout writes, so the layout is chosen when the DB is created, recorded in
/// its metadata column, and kept for the life of the DB, whatever the config says later; see <see cref="Resolve"/>.
/// </remarks>
/// <param name="ElideStorageLeaves">Storage trie leaves are not stored; each is rebuilt from the flat slot under its path.</param>
/// <param name="ElideStateLeaves">State trie leaves are stored as a stub of the account hash bytes the flat account key lacks.</param>
/// <param name="StorageTrieBucketSize">Storage trie nodes whose subtree holds at most this many slots are not stored; 0 for none.</param>
public sealed record FlatTrieLayout(bool ElideStorageLeaves, bool ElideStateLeaves, int StorageTrieBucketSize)
{
    /// <summary>The largest <see cref="StorageTrieBucketSize"/>, bounded by the 7-bit slot counts the write side keeps.</summary>
    public const int MaxStorageTrieBucketSize = 31;

    private const byte EncodingVersion = 1;
    private const byte StorageLeavesFlag = 1;
    private const byte StateLeavesFlag = 2;

    /// <summary>Every trie node is stored, as by a DB created before the layout was configurable.</summary>
    public static readonly FlatTrieLayout Full = new(false, false, 0);

    /// <summary>The most slots under a storage trie node that is rebuilt from flat storage instead of stored; 0 when every node is stored.</summary>
    public int ElidedStorageSlots => StorageTrieBucketSize > 0 ? StorageTrieBucketSize : ElideStorageLeaves ? 1 : 0;

    /// <summary>The layout <paramref name="config"/> asks a new DB to use.</summary>
    /// <exception cref="InvalidConfigurationException"><see cref="IFlatDbConfig.StorageTrieBucketSize"/> is out of range.</exception>
    public static FlatTrieLayout FromConfig(IFlatDbConfig config)
    {
        if (config.StorageTrieBucketSize is < 0 or > MaxStorageTrieBucketSize)
            throw new InvalidConfigurationException(
                $"{nameof(IFlatDbConfig)}.{nameof(IFlatDbConfig.StorageTrieBucketSize)} must be between 0 and {MaxStorageTrieBucketSize}, but is {config.StorageTrieBucketSize}.", -1);

        // A bucket of one slot is a leaf, so buckets elide leaves too.
        return new FlatTrieLayout(config.ElideStorageLeaves || config.StorageTrieBucketSize > 0, config.ElideStateLeaves, config.StorageTrieBucketSize);
    }

    /// <summary>Decides the layout of the flat DB: the recorded one, else the configured one for a new DB, which is then recorded.</summary>
    /// <remarks>
    /// A DB holding state but no record was created before the layout was configurable, so it is <see cref="Full"/>. A config
    /// that differs from the layout in use is logged and ignored, unless <see cref="IFlatDbConfig.ConvertTrieLayout"/> asks to
    /// convert the DB to a layout that elides more; otherwise changing the layout needs a resync from an empty DB. A wipe for
    /// a resync keeps the record, like the other format markers. Only the <see cref="FlatLayout.Flat"/> key layout
    /// implements elision; any other is <see cref="Full"/>.
    /// </remarks>
    public static FlatTrieLayout Resolve(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, ILogManager logManager)
    {
        ILogger logger = logManager.GetClassLogger<FlatTrieLayout>();
        FlatTrieLayout configured = FromConfig(config);
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        FlatTrieLayout layout;
        if (config.Layout != FlatLayout.Flat)
        {
            layout = Full;
            if (configured != Full && logger.IsWarn)
                logger.Warn($"Flat DB trie layout {configured} needs the {FlatLayout.Flat} layout, but the layout is {config.Layout}; storing every trie node.");
        }
        else if ((BasePersistence.ReadTrieLayout(metadata) ?? (IsEmpty(db) ? null : Full)) is not { } existing)
        {
            layout = configured;
            BasePersistence.WriteTrieLayout(metadata, layout);
        }
        else if (existing == configured)
        {
            layout = existing;
        }
        else if (config.ConvertTrieLayout && FlatTrieLayoutConverter.CanConvert(existing, configured) && !config.TrieNodeLogEnabled
            && BasePersistence.ReadMigrationCursor(metadata) is null)
        {
            new FlatTrieLayoutConverter(db, logManager).Convert(existing, configured);
            layout = configured;
        }
        else
        {
            layout = existing;
            if (logger.IsWarn)
                logger.Warn($"Flat DB keeps its trie layout {existing}; the configured {configured} needs a resync from an empty DB" +
                    (FlatTrieLayoutConverter.CanConvert(existing, configured) ? $", or {nameof(IFlatDbConfig)}.{nameof(IFlatDbConfig.ConvertTrieLayout)} with the trie node log off and no migration running." : "."));
        }

        if (logger.IsInfo) logger.Info($"Flat DB trie layout: {layout}");
        FlatDbColumnSizes.Log(db, logger, "at startup");
        return layout;
    }

    private static bool IsEmpty(IColumnsDb<FlatDbColumns> db)
    {
        if (BasePersistence.ReadCurrentState(db.GetColumnDb(FlatDbColumns.Metadata)) != StateId.PreGenesis) return false;
        foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>())
        {
            if (column != FlatDbColumns.Metadata && ((ISortedKeyValueStore)db.GetColumnDb(column)).FirstKey is not null) return false;
        }

        return true;
    }

    /// <summary>Encodes the layout as its metadata record: a version, the leaf flags and the bucket size.</summary>
    internal byte[] Encode() =>
        [EncodingVersion, (byte)((ElideStorageLeaves ? StorageLeavesFlag : 0) | (ElideStateLeaves ? StateLeavesFlag : 0)), (byte)StorageTrieBucketSize];

    /// <exception cref="InvalidConfigurationException">The record is not one this version writes.</exception>
    internal static FlatTrieLayout Decode(ReadOnlySpan<byte> record) =>
        record is [EncodingVersion, var flags, var bucketSize] && (flags & ~(StorageLeavesFlag | StateLeavesFlag)) == 0 && bucketSize <= MaxStorageTrieBucketSize
            ? new FlatTrieLayout((flags & StorageLeavesFlag) != 0, (flags & StateLeavesFlag) != 0, bucketSize)
            : throw new InvalidConfigurationException(
                $"Flat DB metadata contains an unrecognized trie layout '{Convert.ToHexString(record)}'. The DB may be corrupt or was written by a newer version.", -1);

    public override string ToString() =>
        $"{nameof(ElideStorageLeaves)}={ElideStorageLeaves}, {nameof(ElideStateLeaves)}={ElideStateLeaves}, {nameof(StorageTrieBucketSize)}={StorageTrieBucketSize}";
}
