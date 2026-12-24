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
/// <param name="ElideStateLeaves">State trie leaves are stored as a stub holding the account hash.</param>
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
    private const byte FullAddressStorageKeysFlag = 4;

    /// <summary>Flat storage keys start with the whole 20-byte address hash, not with its first 4 bytes.</summary>
    /// <remarks>
    /// A storage leaf is rebuilt from a range read of the flat slots under its path. With the whole address leading the key,
    /// that range holds only the slots of the leaf's account; with only 4 bytes leading, it holds the slots of every account
    /// that shares them. So <see cref="ElideStorageLeaves"/> needs these keys, and only a new DB gets them, as the flat
    /// columns are not rewritten. The default follows <see cref="ElideStorageLeaves"/>.
    /// </remarks>
    public bool FullAddressStorageKeys { get; init; } = ElideStorageLeaves;

    /// <summary>Every trie node is stored, as by a DB created before the layout was configurable.</summary>
    public static readonly FlatTrieLayout Full = new(false, false);

    /// <summary>The most slots under a storage trie node that is rebuilt from flat storage; 0 when every storage node is stored.</summary>
    public int ElidedStorageSlots => StorageTrieBucketSize > 0 ? StorageTrieBucketSize : ElideStorageLeaves ? 1 : 0;

    /// <summary>The layout <paramref name="config"/> asks a new DB to use; an unset flag elides.</summary>
    /// <remarks>Flat history reads the flat storage column with split keys, so with history on, storage leaves and buckets are stored.</remarks>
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

        bool elideStorage = elide && !config.HistoryEnabled;
        return new(elideStorage, elide, elideStorage ? bucketSize : 0);
    }

    /// <summary>Decides the layout of the flat DB: the recorded one, else the configured one for a new DB, which is then recorded.</summary>
    /// <remarks>
    /// A DB holding state but no record was created before the layout was configurable, so it is <see cref="Full"/>. A config
    /// that differs from the layout in use is ignored, unless <see cref="IFlatDbConfig.ConvertTrieLayout"/> asks to convert
    /// the DB to a layout that elides more; otherwise changing the layout needs a resync from an empty DB. The same setting
    /// completes a conversion that a crash or a cancellation stopped part-way. A wipe for a
    /// resync keeps the record, like the other format markers. Only the <see cref="FlatLayout.Flat"/> key layout
    /// implements elision; any other is <see cref="Full"/>. A conversion keeps the <see cref="FullAddressStorageKeys"/> of the
    /// DB, so it elides storage leaves and buckets only in a DB that already has those keys, unless <see cref="IFlatDbConfig.ConvertStorageKeys"/> rewrites the keys first.
    /// </remarks>
    /// <exception cref="InvalidConfigurationException">The record is unknown, or the DB has full-address storage keys and flat history is on.</exception>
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
        if (BasePersistence.ReadStorageKeyConversion(metadata))
        {
            throw new InvalidConfigurationException(
                "The rewrite of the flat DB storage keys did not finish, so the flat DB holds keys of both shapes. Delete the flat DB and resync.", -1);
        }

        if (existing is { FullAddressStorageKeys: true } && config.HistoryEnabled)
        {
            throw new InvalidConfigurationException(
                $"Flat DB keys storage slots by the full address, which flat history cannot read. Set FlatDb.{nameof(IFlatDbConfig.HistoryEnabled)}=false, " +
                "or delete the flat DB and resync with history on.", -1);
        }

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

        if (existing is { FullAddressStorageKeys: false } && canConvert && config.ConvertStorageKeys && configured.ElideStorageLeaves)
            existing = new FlatStorageKeyConverter(db, logManager).Convert(existing, cancellationToken);

        FlatTrieLayout target = existing is null ? configured
            : new(configured.ElideStorageLeaves && existing.FullAddressStorageKeys, configured.ElideStateLeaves,
                existing.FullAddressStorageKeys ? configured.StorageTrieBucketSize : 0)
            { FullAddressStorageKeys = existing.FullAddressStorageKeys };
        FlatTrieLayout layout;
        if (existing is null)
        {
            layout = configured;
            BasePersistence.WriteTrieLayout(metadata, layout);
            if ((config.ElideTrieLeaves is true || config.StorageTrieBucketSize > 0) && config.HistoryEnabled && logger.IsWarn)
                logger.Warn("Flat history reads the flat storage column by split keys, so the new flat DB stores the storage trie leaves.");
        }
        else if (existing == target || !FlatTrieLayoutConverter.CanConvert(existing, target))
        {
            layout = existing;
            if (existing != target && logger.IsWarn)
                logger.Warn($"Flat DB keeps its trie layout {existing}; the configured {target} stores more trie nodes and needs a resync from an empty DB.");
        }
        else if (canConvert)
        {
            new FlatTrieLayoutConverter(db, logManager).Convert(existing, target, cancellationToken);
            layout = target;
        }
        else
        {
            layout = existing;
            if (logger.IsInfo)
                logger.Info($"Flat DB trie layout is {existing}. FlatDb.{nameof(IFlatDbConfig.ConvertTrieLayout)}=true converts it to {target} " +
                    "with the trie node log off and no state migration running, at startup, with JSON-RPC down until it ends.");
        }

        if (target.ElideStorageLeaves != configured.ElideStorageLeaves && logger.IsInfo)
            logger.Info("Flat DB keeps its storage trie leaves, as it keys storage slots by a split address; a conversion stubs only its state leaves. " +
                "Only a new flat DB elides storage leaves.");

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

    /// <summary>Encodes the layout as its metadata record: a version, the layout flags and the bucket size.</summary>
    internal byte[] Encode() =>
        [EncodingVersion, (byte)((ElideStorageLeaves ? StorageLeavesFlag : 0) | (ElideStateLeaves ? StateLeavesFlag : 0) | (FullAddressStorageKeys ? FullAddressStorageKeysFlag : 0)), (byte)StorageTrieBucketSize];

    /// <exception cref="InvalidConfigurationException">
    /// The record is not one this version writes, such as one that elides storage leaves or buckets without <see cref="FullAddressStorageKeys"/>.
    /// </exception>
    internal static FlatTrieLayout Decode(ReadOnlySpan<byte> record) =>
        record is [EncodingVersion, var flags, var bucketSize]
        && (flags & ~(StorageLeavesFlag | StateLeavesFlag | FullAddressStorageKeysFlag)) == 0
        && bucketSize <= MaxStorageTrieBucketSize && (bucketSize == 0 || (flags & StorageLeavesFlag) != 0)
        && ((flags & StorageLeavesFlag) == 0 || (flags & FullAddressStorageKeysFlag) != 0)
            ? new FlatTrieLayout((flags & StorageLeavesFlag) != 0, (flags & StateLeavesFlag) != 0, bucketSize) { FullAddressStorageKeys = (flags & FullAddressStorageKeysFlag) != 0 }
            : throw new InvalidConfigurationException(
                $"Flat DB metadata contains an unrecognized trie layout '{Convert.ToHexString(record)}'. The DB may be corrupt or was written by a newer version.", -1);

    public override string ToString() =>
        $"{nameof(ElideStorageLeaves)}={ElideStorageLeaves}, {nameof(ElideStateLeaves)}={ElideStateLeaves}, {nameof(StorageTrieBucketSize)}={StorageTrieBucketSize}, {nameof(FullAddressStorageKeys)}={FullAddressStorageKeys}";
}
