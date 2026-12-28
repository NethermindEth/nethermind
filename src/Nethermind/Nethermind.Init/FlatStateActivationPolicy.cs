// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using Autofac.Features.AttributeFilters;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.Init;

/// <summary>
/// Resolves whether the node actually runs on the flat state backend, as opposed to patricia. The decision
/// combines the configured preference with the on-disk state (existing flat/patricia DBs, import settings).
/// </summary>
public sealed class FlatStateActivationPolicy(
    IFlatDbConfig flatDbConfig,
    IHardwareInfo hardwareInfo,
    Lazy<IColumnsDb<FlatDbColumns>> flatDb,
    [KeyFilter(DbNames.State)] Lazy<IDb> patriciaStateDb,
    ISyncConfig syncConfig,
    IInitConfig initConfig,
    IFileSystem fileSystem,
    ILogManager logManager,
    IFlatTreeSyncSupport flatTreeSyncSupport)
{
    internal static readonly long LowMemoryLayoutThreshold = 16.GiB;

    private readonly bool _result = Compute(flatDbConfig, hardwareInfo, flatDb, patriciaStateDb, syncConfig, flatTreeSyncSupport, initConfig, fileSystem, logManager.GetClassLogger<FlatStateActivationPolicy>());

    public bool ShouldTurnOnFlatDb() => _result;

    private static bool Compute(IFlatDbConfig flatDbConfig, IHardwareInfo hardwareInfo, Lazy<IColumnsDb<FlatDbColumns>> flatDb, Lazy<IDb> patriciaStateDb, ISyncConfig syncConfig, IFlatTreeSyncSupport flatTreeSyncSupport, IInitConfig initConfig, IFileSystem fileSystem, ILogger logger)
    {
        bool activateFlat = DecideBackend(flatDbConfig, flatDb, patriciaStateDb, syncConfig, flatTreeSyncSupport, initConfig, fileSystem, logger);
        if (activateFlat) AdviseLayoutForMemory(flatDbConfig, hardwareInfo, logger);
        return activateFlat;
    }

    private static void AdviseLayoutForMemory(IFlatDbConfig flatDbConfig, IHardwareInfo hardwareInfo, ILogger logger)
    {
        if (flatDbConfig.Layout == FlatLayout.FlatInTrie) return;
        if (flatDbConfig.HistoryEnabled) return;
        if (hardwareInfo.AvailableMemoryBytes >= LowMemoryLayoutThreshold) return;
        if (!logger.IsWarn) return;

        logger.Warn(
            $"Detected {hardwareInfo.AvailableMemoryBytes / 1.GiB} GB of available memory while running the flat DB with the '{flatDbConfig.Layout}' layout. " +
            $"The '{nameof(FlatLayout.FlatInTrie)}' layout is recommended for machines with less than {LowMemoryLayoutThreshold / 1.GiB} GB of RAM. " +
            $"Set '--FlatDb.Layout {nameof(FlatLayout.FlatInTrie)}' to switch (requires a fresh flat DB sync).");
    }

    private static bool DecideBackend(IFlatDbConfig flatDbConfig, Lazy<IColumnsDb<FlatDbColumns>> flatDb, Lazy<IDb> patriciaStateDb, ISyncConfig syncConfig, IFlatTreeSyncSupport flatTreeSyncSupport, IInitConfig initConfig, IFileSystem fileSystem, ILogger logger)
    {
        if (!flatDbConfig.Enabled)
        {
            // Do not open the flat RocksDB here: resolving IPersistence creates column families
            // on patricia-only nodes and can throw on a stale layout. RocksDB writes CURRENT
            // as soon as the DB is opened, including an empty one, so the signal for state
            // worth keeping is an SST file.
            if (HasSstFile(fileSystem, DbNames.Flat.GetApplicationResourcePath(initConfig.BaseDbPath)))
            {
                throw new InvalidConfigurationException(
                    $"Refusing --FlatDb.Enabled=false on an existing flat DB: that would discard the complete flat state and full-resync. Keep FlatDb.Enabled=true, or delete the '{DbNames.Flat}', '{DbNames.FlatHistory}' and 'persistedSnapshot' directories under '{initConfig.BaseDbPath}' to start over on patricia.",
                    -1);
            }

            if (logger.IsInfo) logger.Info("State backend: patricia (flat DB disabled).");
            return false;
        }

        // The metadata is read off the columns DB rather than through IPersistence: constructing a persistence latches
        // its slot encoding from the pre-wipe DB, which a repair that dropped the metadata would resolve as raw.
        IColumnsDb<FlatDbColumns> db = flatDb.Value;
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        StateId flatState = BasePersistence.ReadCurrentState(metadata);
        bool flatHasData = flatState != StateId.PreGenesis;
        // A DB wiped for a resync holds no state pointer until the sync completes; it is still the active backend.
        bool wipedForSync = BasePersistence.ReadWipedForSync(metadata);

        bool wipe = false;
        bool startMigration = false;
        bool? patriciaHasData = null;
        if (flatHasData && wipedForSync)
        {
            if (logger.IsWarn)
                logger.Warn(db.WasRepairedOnOpen
                    ? "An interrupted flat DB wipe was detected after a RocksDB auto-repair; it will be redone before the state sync."
                    : "An interrupted flat DB wipe was detected; it will be redone before the state sync.");
            wipe = true;
        }
        else if (db.WasRepairedOnOpen)
        {
            // Only resync when flat was the active backend. An unused empty flat DB that RocksDB
            // repaired must not flip a healthy patricia node onto Flat. The data columns are checked too,
            // since the repair may have dropped the state pointer itself.
            patriciaHasData = HasAnyKey(patriciaStateDb.Value);
            bool flatWasActive = flatHasData || wipedForSync || HasAnyDataKey(db) || !patriciaHasData.Value;
            if (flatDbConfig.OnRepair == FlatDbOnRepair.Resync && flatWasActive)
            {
                if (logger.IsError)
                    logger.Error("Flat DB was auto-repaired by RocksDB; the flat state will be wiped and state-synced again (FlatDb.OnRepair=Resync).");
                wipe = true;
            }
            else
            {
                if (flatWasActive)
                {
                    if (logger.IsError)
                        logger.Error("Flat DB was auto-repaired by RocksDB; keeping repaired data (FlatDb.OnRepair=Ignore). This node may diverge.");
                }
                else if (logger.IsWarn)
                {
                    logger.Warn("Flat DB was auto-repaired by RocksDB but holds no state; the patricia backend stays active and the repair is acknowledged.");
                }
                db.AcknowledgeRepair();
            }
        }

        bool existingFlat = flatHasData && !wipe;
        bool activateFlat;
        if (wipe)
        {
            activateFlat = true;
        }
        else if (existingFlat)
        {
            if (logger.IsInfo) logger.Info("State backend: flat (existing flat DB detected).");
            activateFlat = true;
        }
        else if (wipedForSync)
        {
            if (logger.IsInfo) logger.Info("State backend: flat (resuming the state sync after a flat DB wipe).");
            activateFlat = true;
        }
        else if (flatDbConfig.ImportFromPruningTrieState)
        {
            if (logger.IsInfo) logger.Info("State backend: flat (importing from patricia trie state).");
            activateFlat = true;
        }
        else if (flatDbConfig.MigrateFromPruningTrieState && (patriciaHasData ??= HasAnyKey(patriciaStateDb.Value)))
        {
            startMigration = true;
            if (logger.IsInfo) logger.Info("State backend: flat (migrating from patricia trie state in the background).");
            activateFlat = true;
        }
        else if (patriciaHasData ??= HasAnyKey(patriciaStateDb.Value))
        {
            if (logger.IsInfo) logger.Info("State backend: patricia (existing patricia state detected).");
            activateFlat = false;
        }
        else
        {
            if (logger.IsInfo) logger.Info("State backend: flat (fresh node, flat DB enabled).");
            activateFlat = true;
        }

        if (activateFlat && syncConfig.SynchronizationEnabled && syncConfig.SnapSync
            && initConfig.DiagnosticMode is DiagnosticMode.ReadOnlyDb or DiagnosticMode.RpcDb)
            throw new InvalidConfigurationException($"Flat SNAP requires atomic storage writes, which Init.DiagnosticMode={initConfig.DiagnosticMode} does not support.", ExitCodes.ForbiddenOptionValue);

        // A wipe deletes the cursor, ending the migration.
        bool migrating = startMigration || (activateFlat && !wipe && BasePersistence.ReadMigrationCursor(metadata) is not null);
        if (activateFlat
            && syncConfig.FastSync
            && !syncConfig.SnapSync
            && !flatTreeSyncSupport.AllowsTreeSync
            && !migrating
            && !(flatDbConfig.ImportFromPruningTrieState && (patriciaHasData ?? HasAnyKey(patriciaStateDb.Value))))
        {
            string? conflict = flatTreeSyncSupport.ConfigConflict;

            // TreeSync holes only form during state sync. An already-synced flat node can keep serving. One that holds
            // only genesis, as while it still syncs headers, has its state sync ahead.
            if (existingFlat && flatState.BlockNumber != 0)
            {
                if (logger.IsWarn)
                    logger.Warn(conflict is null
                        ? "FlatDb with FastSync and SnapSync=false is unsupported for new state sync. This node already has flat state and will keep it. Set Sync.SnapSync=true."
                        : $"{conflict} This node already has flat state and will keep it.");
            }
            else if (conflict is not null)
            {
                throw new InvalidConfigurationException(conflict, ExitCodes.ForbiddenOptionValue);
            }
            else
            {
                // Only a fresh datadir can fall back to patricia: the SST probe above refuses Enabled=false on any other.
                string remedy = wipe && flatHasData && !wipedForSync
                    ? "The flat DB needs a resync after a RocksDB auto-repair. Set Sync.SnapSync=true, or FlatDb.OnRepair=Ignore to keep the repaired data."
                    : wipe || wipedForSync || HasSstFile(fileSystem, DbNames.Flat.GetApplicationResourcePath(initConfig.BaseDbPath))
                        ? "The flat DB holds no state to keep and needs a state sync. Set Sync.SnapSync=true."
                        : "Set Sync.SnapSync=true, or FlatDb.Enabled=false to stay on patricia (fresh datadir only).";
                throw new InvalidConfigurationException(
                    $"FlatDb with FastSync requires SnapSync. Legacy TreeSync on Flat leaves permanent holes (HeaderGasUsedMismatch). {remedy}",
                    -1);
            }
        }

        if (migrating)
        {
            ValidateMigration(flatDbConfig);
            if (startMigration) StartMigration(db, metadata, initConfig);
        }

        // Refused before the wipe, so a node whose config is fixed wipes on its next start rather than losing its state first.
        if (wipe) WipeForResync(db, flatDbConfig, logger);
        return activateFlat;
    }

    /// <summary>Records the start of a migration from the patricia trie state, unless one has started already.</summary>
    /// <remarks>
    /// Leftover flat data, as an interrupted import leaves, is refused: reads would trust it over the trie state. The cursor
    /// is not flushed: the flat state pointer, written after it through the same write-ahead log, marks the migration started.
    /// </remarks>
    private static void StartMigration(IColumnsDb<FlatDbColumns> db, IDb metadata, IInitConfig initConfig)
    {
        if (BasePersistence.ReadMigrationCursor(metadata) is not null) return;
        if (HasAnyDataKey(db))
        {
            throw new InvalidConfigurationException(
                $"Cannot migrate from the patricia trie state: the flat DB holds leftover data, for example from an interrupted import. Delete the '{DbNames.Flat}' directory under '{initConfig.BaseDbPath}' and start again.",
                ExitCodes.ForbiddenOptionValue);
        }

        BasePersistence.WriteMigrationCursor(metadata, MigrationCursor.Start);
    }

    private static void ValidateMigration(IFlatDbConfig flatDbConfig)
    {
        string? conflict = flatDbConfig switch
        {
            { Layout: FlatLayout.PreimageFlat or FlatLayout.PreimageFlatV1 } => $"FlatDb.{nameof(IFlatDbConfig.Layout)}={flatDbConfig.Layout}, which keys state by preimages the trie state does not hold",
            { HistoryEnabled: true } => $"FlatDb.{nameof(IFlatDbConfig.HistoryEnabled)}, whose capture reads flat state the migration has not copied yet",
            _ => null,
        };
        if (conflict is not null)
        {
            throw new InvalidConfigurationException(
                $"The flat DB is migrating from the patricia trie state, which does not support {conflict}. Change the setting, and restart.",
                ExitCodes.ForbiddenOptionValue);
        }
    }

    internal static bool HasSstFile(IFileSystem fileSystem, string directory)
    {
        try
        {
            return fileSystem.Directory.EnumerateFiles(directory, "*.sst").Any();
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <remarks>
    /// The wipe runs here rather than being left to the snap sync's own clear: an interrupted wipe must be redone
    /// before anything reads the DB, and the patricia import writes over the surviving repaired keys without clearing them.
    /// The repair is acknowledged only after the wipe is flushed, so a crash in between redoes the wipe.
    /// </remarks>
    private static void WipeForResync(IColumnsDb<FlatDbColumns> db, IFlatDbConfig flatDbConfig, ILogger logger)
    {
        BasePersistence.ClearAllColumns(db);
        db.Flush();
        db.AcknowledgeRepair();
        if (logger.IsInfo) logger.Info("Flat DB wiped; the state sync refills it.");
        // History keeps its watermark across this wipe. HistoryWriter.SeedPivot refuses the new pivot at FinalizeSync,
        // which cannot be retried in-process: a windowed history when the pivot lands inside its captured window, an
        // unwindowed one whenever it already holds history, since its rows resolve through the state the sync replaces.
        if (flatDbConfig.HistoryEnabled && logger.IsWarn)
            logger.Warn("The flatHistory DB was not wiped. Stop the node and wipe it too, or the state sync cannot finish.");
    }

    private static bool HasAnyDataKey(IColumnsDb<FlatDbColumns> db)
    {
        foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>())
        {
            if (column != FlatDbColumns.Metadata && HasAnyKey(db.GetColumnDb(column))) return true;
        }

        return false;
    }

    private static bool HasAnyKey(IDb db)
    {
        // Ordered, so not tailing: a wipe leaves a range tombstone in each data column, which a tailing iterator fails on
        // once compaction moves it below L0.
        foreach (byte[] _ in db.GetAllKeys(ordered: true)) return true;
        return false;
    }
}
