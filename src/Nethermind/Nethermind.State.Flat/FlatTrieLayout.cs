// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
/// <param name="StorageTrieBucketSize">Storage trie nodes whose subtree holds at most this many slots are left out by snap sync and
/// the conversion and rebuilt from flat; 0 for none. Implies <paramref name="ElideStorageLeaves"/>.</param>
public sealed record FlatTrieLayout(bool ElideStorageLeaves, bool ElideStateLeaves, int StorageTrieBucketSize = 0)
{
    /// <summary>The largest <see cref="StorageTrieBucketSize"/>, which keeps the range read of a rebuild short.</summary>
    public const int MaxStorageTrieBucketSize = 31;

    /// <summary>The <see cref="StorageTrieBucketSize"/> of a new DB when <see cref="IFlatDbConfig.StorageTrieBucketSize"/> is unset.</summary>
    public const int DefaultStorageTrieBucketSize = 16;

    private const byte EncodingVersion = 1;
    private const byte StorageLeavesFlag = 1;
    private const byte StateLeavesFlag = 2;

    /// <summary>Every trie node is stored, as by a DB created before the layout was configurable.</summary>
    public static readonly FlatTrieLayout Full = new(false, false);

    /// <summary>The most slots under a storage trie node that is rebuilt from flat storage; 0 when every storage node is stored.</summary>
    public int ElidedStorageSlots => StorageTrieBucketSize > 0 ? StorageTrieBucketSize : ElideStorageLeaves ? 1 : 0;

    /// <summary>The layout <paramref name="config"/> asks a new DB to use; an unset flag elides.</summary>
    /// <exception cref="InvalidConfigurationException"><see cref="IFlatDbConfig.StorageTrieBucketSize"/> is out of range, or set with trie leaves stored.</exception>
    public static FlatTrieLayout FromConfig(IFlatDbConfig config)
    {
        bool elide = config.ElideTrieLeaves ?? true;
        int bucketSize = config.StorageTrieBucketSize ?? (elide ? DefaultStorageTrieBucketSize : 0);
        if (bucketSize is < 0 or > MaxStorageTrieBucketSize)
            throw new InvalidConfigurationException(
                $"{nameof(IFlatDbConfig)}.{nameof(IFlatDbConfig.StorageTrieBucketSize)} must be between 0 and {MaxStorageTrieBucketSize}, but is {bucketSize}.", -1);
        if (bucketSize > 0 && !elide)
            throw new InvalidConfigurationException(
                $"{nameof(IFlatDbConfig)}.{nameof(IFlatDbConfig.StorageTrieBucketSize)} elides storage leaves too, so it needs {nameof(IFlatDbConfig.ElideTrieLeaves)} unset or true.", -1);

        return new(elide, elide, bucketSize);
    }

    /// <summary>Decides the layout of the flat DB: the recorded one, else the configured one for a new DB, which is then recorded.</summary>
    /// <remarks>
    /// A DB holding state but no record was created before the layout was configurable, so it is <see cref="Full"/>. A config
    /// that differs from the layout in use is ignored, unless <see cref="IFlatDbConfig.ConvertTrieLayout"/> asks to convert
    /// the DB to a layout that elides more; otherwise changing the layout needs a resync from an empty DB. The same setting
    /// completes a conversion that a crash or a cancellation stopped part-way. A wipe for a
    /// resync keeps the record, like the other format markers. Only the <see cref="FlatLayout.Flat"/> key layout
    /// implements elision; any other is <see cref="Full"/>.
    /// </remarks>
    public static FlatTrieLayout Resolve(IColumnsDb<FlatDbColumns> db, IFlatDbConfig config, ILogManager logManager, CancellationToken cancellationToken = default)
    {
        ILogger logger = logManager.GetClassLogger<FlatTrieLayout>();
        if (config.Layout != FlatLayout.Flat)
        {
            if (config.ElideTrieLeaves is true || config.StorageTrieBucketSize > 0)
            {
                if (logger.IsWarn) logger.Warn($"Flat DB trie leaf elision needs the {FlatLayout.Flat} layout, but the layout is {config.Layout}; storing every trie node.");
            }

            return Full;
        }

        BasePersistence.ValidateLayout(db, FlatLayout.Flat);
        FlatTrieLayout configured = FromConfig(config);
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        FlatTrieLayout? existing = BasePersistence.ReadTrieLayout(metadata) ?? (IsEmpty(db) ? null : Full);
        bool canConvert = config.ConvertTrieLayout && !config.TrieNodeLogEnabled && BasePersistence.ReadMigrationCursor(metadata) is null;
        if (existing is not null && BasePersistence.ReadTrieLayoutConversion(metadata) is { } pendingFrom)
        {
            if (canConvert)
            {
                new FlatTrieLayoutConverter(db, logManager).Convert(pendingFrom, existing, cancellationToken);
            }
            else if (logger.IsWarn)
            {
                logger.Warn($"The conversion of the flat DB trie layout from {pendingFrom} to {existing} did not finish, so the DB keeps trie nodes " +
                    $"its layout does not need. FlatDb.{nameof(IFlatDbConfig.ConvertTrieLayout)}=true finishes it.");
            }
        }

        FlatTrieLayout layout;
        if (existing is null)
        {
            layout = configured;
            BasePersistence.WriteTrieLayout(metadata, layout);
        }
        else if (existing == configured || !FlatTrieLayoutConverter.CanConvert(existing, configured))
        {
            layout = existing;
            if (existing != configured && logger.IsWarn)
                logger.Warn($"Flat DB keeps its trie layout {existing}; the configured {configured} stores more trie nodes and needs a resync from an empty DB.");
        }
        else if (canConvert)
        {
            new FlatTrieLayoutConverter(db, logManager).Convert(existing, configured, cancellationToken);
            layout = configured;
        }
        else
        {
            layout = existing;
            if (logger.IsInfo)
                logger.Info($"Flat DB trie layout is {existing}. FlatDb.{nameof(IFlatDbConfig.ConvertTrieLayout)}=true converts it to {configured} " +
                    "at startup with the trie node log off and no state migration running; JSON-RPC is down until it ends.");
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

    /// <summary>Encodes the layout as its metadata record: a version, the elision flags and the bucket size.</summary>
    internal byte[] Encode() =>
        [EncodingVersion, (byte)((ElideStorageLeaves ? StorageLeavesFlag : 0) | (ElideStateLeaves ? StateLeavesFlag : 0)), (byte)StorageTrieBucketSize];

    /// <exception cref="InvalidConfigurationException">The record is not one this version writes.</exception>
    internal static FlatTrieLayout Decode(ReadOnlySpan<byte> record) =>
        record is [EncodingVersion, var flags, var bucketSize] && (flags & ~(StorageLeavesFlag | StateLeavesFlag)) == 0
            && bucketSize <= MaxStorageTrieBucketSize && (bucketSize == 0 || (flags & StorageLeavesFlag) != 0)
            ? new FlatTrieLayout((flags & StorageLeavesFlag) != 0, (flags & StateLeavesFlag) != 0, bucketSize)
            : throw new InvalidConfigurationException(
                $"Flat DB metadata contains an unrecognized trie layout '{Convert.ToHexString(record)}'. The DB may be corrupt or was written by a newer version.", -1);

    public override string ToString() =>
        $"{nameof(ElideStorageLeaves)}={ElideStorageLeaves}, {nameof(ElideStateLeaves)}={ElideStateLeaves}, {nameof(StorageTrieBucketSize)}={StorageTrieBucketSize}";
}
