// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using Nethermind.Api;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Db;
using static Nethermind.Core.Test.Db.SpyFlatColumnsDb;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Init;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.Xdc;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Module;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class FlatStateActivationPolicyTests
{
    [Flags]
    public enum Flags
    {
        None = 0,
        Enabled = 1,
        FlatHasData = 2,
        ImportFromPruningTrieState = 4,
        PatriciaHasData = 8,
        WipedForSync = 16,
        Repaired = 32,
        FlatDataKeys = 64,
        FastSync = 128,
        SnapSync = 256,
        MigrateFromPruningTrieState = 512,
        Migrating = 1024,
        TreeSyncAllowed = 2048,
        FlatHasGenesis = 4096
    }

    public enum RepairOutcome
    {
        Untouched,
        Acknowledged,
        Wiped
    }

    // Branch 1: Enabled=false, no flat directory → false
    // Branch 2: Enabled=true, flat persistence has committed state → true
    // Branch 3: Enabled=true, no committed state, flat was wiped for a state sync → true
    // Branch 4: Enabled=true, no committed state, ImportFromPruningTrieState=true → true
    // Branch 5: Enabled=true, no committed state, ImportFromPruningTrieState=false, patricia has data → false
    // Branch 6: Enabled=true, no committed state, ImportFromPruningTrieState=false, no patricia data → true
    [TestCase(Flags.None, false, Description = "Disabled, no flat directory → false")]
    [TestCase(Flags.Enabled | Flags.FlatHasData, true, Description = "Flat has committed state → true")]
    [TestCase(Flags.Enabled | Flags.WipedForSync | Flags.PatriciaHasData, true, Description = "Restart during the resync on a migrated node stays flat")]
    [TestCase(Flags.Enabled | Flags.WipedForSync, true, Description = "Wiped for sync, no patricia state → true")]
    [TestCase(Flags.Enabled | Flags.ImportFromPruningTrieState, true, Description = "ImportFromPruningTrieState=true → true")]
    [TestCase(Flags.Enabled | Flags.PatriciaHasData, false, Description = "Patricia has data → false")]
    [TestCase(Flags.Enabled, true, Description = "Fresh node, flat enabled → true")]
    [TestCase(Flags.Enabled | Flags.FastSync | Flags.SnapSync, true, Description = "Fresh, fast + snap → true")]
    [TestCase(Flags.Enabled | Flags.ImportFromPruningTrieState | Flags.PatriciaHasData | Flags.FastSync, true, Description = "Import from patricia, fast without snap → true")]
    public void ShouldTurnOnFlatDb_ReturnsExpected(Flags flags, bool expected)
    {
        FlatStateActivationPolicy policy = CreatePolicy(
            enabled: flags.HasFlag(Flags.Enabled),
            importFromPruning: flags.HasFlag(Flags.ImportFromPruningTrieState),
            flatHasData: flags.HasFlag(Flags.FlatHasData),
            patriciaHasData: flags.HasFlag(Flags.PatriciaHasData),
            layout: FlatLayout.Flat,
            availableMemoryBytes: 32.GiB,
            logManager: LimboLogs.Instance,
            wipedForSync: flags.HasFlag(Flags.WipedForSync),
            fastSync: flags.HasFlag(Flags.FastSync),
            snapSync: flags.HasFlag(Flags.SnapSync));

        Assert.That(policy.ShouldTurnOnFlatDb(), Is.EqualTo(expected));
    }

    // Advisory fires only when flat is actually activated, the layout is not FlatInTrie, history is off, and available memory < 16 GB.
    [TestCase(true, FlatLayout.Flat, 8, false, true, Description = "Flat active, Flat layout, low RAM → warn")]
    [TestCase(true, FlatLayout.FlatInTrie, 8, false, false, Description = "Already FlatInTrie → no warn")]
    [TestCase(true, FlatLayout.Flat, 32, false, false, Description = "Ample RAM → no warn")]
    [TestCase(false, FlatLayout.Flat, 8, false, false, Description = "Flat disabled (patricia) → no warn")]
    [TestCase(true, FlatLayout.Flat, 8, true, false, Description = "Flat history on → no warn (resolver requires Flat)")]
    public void AdvisesFlatInTrieLayout_OnlyWhenLowMemoryAndFlatActive(bool enabled, FlatLayout layout, int availableMemoryGiB, bool historyEnabled, bool expectWarn)
    {
        TestLogger testLogger = new();
        FlatStateActivationPolicy policy = CreatePolicy(
            enabled: enabled,
            importFromPruning: false,
            flatHasData: false,
            patriciaHasData: false,
            layout: layout,
            availableMemoryBytes: availableMemoryGiB.GiB,
            logManager: new OneLoggerLogManager(new ILogger(testLogger)),
            historyEnabled: historyEnabled);

        bool warned = testLogger.LogList.Any(l => l.Contains("--FlatDb.Layout") && l.Contains(nameof(FlatLayout.FlatInTrie)));
        Assert.That(warned, Is.EqualTo(expectWarn));
    }

    // Soak #13577: repair left CurrentState intact ("already have state") and leftover patricia
    // state/ from a 1.39→2.0 migrate would steal the backend if the wipe fell through.
    [TestCase(Flags.Repaired | Flags.FlatHasData | Flags.PatriciaHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Wiped, TestName = "Repaired flat with leftover patricia resyncs")]
    [TestCase(Flags.Repaired | Flags.FlatHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Wiped, TestName = "Repaired flat resyncs")]
    [TestCase(Flags.Repaired | Flags.FlatDataKeys | Flags.PatriciaHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Wiped, TestName = "Repair that dropped the state pointer still resyncs")]
    [TestCase(Flags.Repaired | Flags.PatriciaHasData, FlatDbOnRepair.Resync, false, RepairOutcome.Acknowledged, TestName = "Repaired empty flat keeps patricia")]
    [TestCase(Flags.Repaired | Flags.WipedForSync | Flags.PatriciaHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Wiped, TestName = "Restart between wipe and acknowledge redoes the wipe")]
    [TestCase(Flags.Repaired | Flags.FlatHasData, FlatDbOnRepair.Ignore, true, RepairOutcome.Acknowledged, TestName = "Repaired flat with Ignore keeps its data")]
    [TestCase(Flags.FlatHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Untouched, TestName = "Unrepaired flat is left alone")]
    [TestCase(Flags.FlatHasData | Flags.WipedForSync | Flags.PatriciaHasData, FlatDbOnRepair.Resync, true, RepairOutcome.Wiped, TestName = "Interrupted wipe is redone")]
    public void Repaired_or_interrupted_flat_db_backend(Flags flags, FlatDbOnRepair onRepair, bool expectFlat, RepairOutcome expectedOutcome)
    {
        PolicySetup setup = CreateSetup(flags | Flags.Enabled, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, onRepair);

        string[] expectedEvents = expectedOutcome switch
        {
            // The wipe commits its marker, then drops the columns, then resets the state pointer.
            RepairOutcome.Wiped => [SpyFlatColumnsDb.WriteEvent, SpyFlatColumnsDb.WriteEvent, SpyFlatColumnsDb.FlushEvent, SpyFlatColumnsDb.AcknowledgeEvent],
            RepairOutcome.Acknowledged => [SpyFlatColumnsDb.AcknowledgeEvent],
            _ => []
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Policy.ShouldTurnOnFlatDb(), Is.EqualTo(expectFlat));
            Assert.That(setup.FlatDb.Events, Is.EqualTo(expectedEvents));
        }
    }

    [TestCase(Flags.Repaired | Flags.PatriciaHasData, FlatDbOnRepair.Resync, "holds no state; the patricia backend stays active")]
    [TestCase(Flags.Repaired | Flags.FlatHasData, FlatDbOnRepair.Ignore, "may diverge")]
    [TestCase(Flags.Repaired | Flags.FlatHasData | Flags.WipedForSync, FlatDbOnRepair.Resync, "interrupted flat DB wipe was detected after a RocksDB auto-repair")]
    public void Repair_logs_what_the_policy_did(Flags flags, FlatDbOnRepair onRepair, string expectedLog)
    {
        TestLogger testLogger = new();
        PolicySetup setup = CreateSetup(flags | Flags.Enabled, FlatLayout.Flat, 32.GiB, new OneLoggerLogManager(new ILogger(testLogger)), onRepair);

        setup.Policy.ShouldTurnOnFlatDb();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testLogger.LogList.Count(l => l.Contains(expectedLog)), Is.EqualTo(1));
            Assert.That(testLogger.LogList.Count(static l => l.Contains("may diverge")), Is.EqualTo(onRepair == FlatDbOnRepair.Ignore ? 1 : 0));
        }
    }

    [TestCase(true, HistoryRetentionMode.Rolling, FlatDbOnRepair.Resync, true)]
    [TestCase(true, HistoryRetentionMode.SinceBlock, FlatDbOnRepair.Resync, true)]
    [TestCase(true, HistoryRetentionMode.None, FlatDbOnRepair.Resync, true)]
    [TestCase(false, HistoryRetentionMode.Rolling, FlatDbOnRepair.Resync, false)]
    [TestCase(true, HistoryRetentionMode.Rolling, FlatDbOnRepair.Ignore, false)]
    public void Wipe_warns_to_wipe_flat_history_whenever_history_is_enabled(bool historyEnabled, HistoryRetentionMode retention, FlatDbOnRepair onRepair, bool expectWarn)
    {
        TestLogger testLogger = new();
        PolicySetup setup = CreateSetup(Flags.Enabled | Flags.Repaired | Flags.FlatHasData, FlatLayout.Flat, 32.GiB,
            new OneLoggerLogManager(new ILogger(testLogger)), onRepair, historyEnabled, retention);

        setup.Policy.ShouldTurnOnFlatDb();

        Assert.That(testLogger.LogList.Count(static l => l.Contains("flatHistory DB was not wiped")), Is.EqualTo(expectWarn ? 1 : 0));
    }

    // ImportFlatDb skips when patricia holds no state, so the import flag alone must not exempt a fresh node.
    [TestCase(Flags.None, Description = "Fresh node")]
    [TestCase(Flags.ImportFromPruningTrieState, Description = "Import flag set, but patricia is empty")]
    [TestCase(Flags.FlatHasGenesis, Description = "Restart before the state sync")]
    public void Fresh_flat_with_fast_sync_and_no_snap_is_refused(Flags flags)
    {
        InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(
            () => CreateSetup(flags | Flags.Enabled | Flags.FastSync, FlatLayout.Flat, 32.GiB, LimboLogs.Instance))!;

        Assert.That(ex.Message, Does.Contain("SnapSync").And.Contain("FlatDb.Enabled"));
    }

    // A wipe leaves nothing to keep serving, so the refusal must come first or the node loses its state and still cannot sync.
    // The remedy must be one that boots the node: Enabled=false is refused on an existing flat DB, and only a repair
    // that kept the state pointer can be booted with OnRepair=Ignore.
    [TestCase(Flags.Repaired | Flags.FlatHasData, "FlatDb.OnRepair=Ignore", Description = "Repaired flat")]
    [TestCase(Flags.Repaired, "holds no state", Description = "Repaired flat, state pointer dropped")]
    [TestCase(Flags.FlatHasData | Flags.WipedForSync, "holds no state", Description = "Interrupted wipe")]
    [TestCase(Flags.WipedForSync, "holds no state", Description = "Resync in progress")]
    // The wipe ends the migration, so the state sync refills flat rather than a migration from the patricia state kept beside it.
    [TestCase(Flags.Repaired | Flags.FlatHasData | Flags.Migrating | Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, "FlatDb.OnRepair=Ignore", Description = "Repaired flat while migrating")]
    [TestCase(Flags.FlatHasData | Flags.WipedForSync | Flags.Migrating | Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, "holds no state", Description = "Interrupted wipe while migrating")]
    [TestCase(Flags.WipedForSync | Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, "holds no state", Description = "Resync in progress after a migration's wipe")]
    public void Resync_with_fast_sync_and_no_snap_is_refused_before_the_wipe(Flags flags, string remedy)
    {
        SpyFlatColumnsDb flatDb = new() { WasRepairedOnOpen = flags.HasFlag(Flags.Repaired) };

        using (Assert.EnterMultipleScope())
        {
            InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(() => CreateSetup(flags | Flags.Enabled | Flags.FastSync, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, flatDb: flatDb))!;
            Assert.That(ex.Message, Does.Contain(remedy).And.Not.Contain("FlatDb.Enabled"));
            Assert.That(flatDb.Events, Is.Empty);
        }
    }

    [TestCase(Flags.None, Description = "Fresh node")]
    [TestCase(Flags.FlatHasGenesis, Description = "Restart before the state sync")]
    [TestCase(Flags.ImportFromPruningTrieState, Description = "Import flag set, but patricia is empty")]
    [TestCase(Flags.WipedForSync | Flags.PatriciaHasData, Description = "Resync in progress, with nodes staged on the trie store")]
    [TestCase(Flags.Repaired | Flags.FlatHasData, Description = "Repaired flat")]
    [TestCase(Flags.FlatHasData | Flags.WipedForSync, Description = "Interrupted wipe")]
    public void Fast_sync_without_snap_runs_on_flat_when_a_plugin_allows_its_tree_sync(Flags flags)
    {
        PolicySetup setup = CreateSetup(flags | Flags.Enabled | Flags.FastSync | Flags.TreeSyncAllowed, FlatLayout.Flat, 32.GiB, LimboLogs.Instance);

        Assert.That(setup.Policy.ShouldTurnOnFlatDb(), Is.True);
    }

    [Test]
    public void Xdc_tree_sync_refuses_unsupported_layouts_before_the_wipe(
        [Values(FlatLayout.PreimageFlat, FlatLayout.PreimageFlatV1, FlatLayout.FlatInTrie)] FlatLayout layout,
        [Values(Flags.None, Flags.FlatHasGenesis, Flags.WipedForSync, Flags.Repaired | Flags.FlatHasData)] Flags flags)
    {
        SpyFlatColumnsDb flatDb = new() { WasRepairedOnOpen = flags.HasFlag(Flags.Repaired) };

        using (Assert.EnterMultipleScope())
        {
            InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(() => CreateSetup(flags | Flags.Enabled | Flags.FastSync | Flags.TreeSyncAllowed, layout, 32.GiB, LimboLogs.Instance, historyEnabled: layout == FlatLayout.FlatInTrie, flatDb: flatDb))!;
            Assert.That(ex.Message, Does.Contain($"FlatDb.Layout={layout}. Use Flat instead").And.Not.Contain("SnapSync"));
            Assert.That(flatDb.Events, Is.Empty);
        }
    }

    [Test]
    public void Existing_flat_with_an_xdc_config_conflict_keeps_serving_and_warns_of_the_conflict()
    {
        TestLogger testLogger = new();
        PolicySetup setup = CreateSetup(Flags.Enabled | Flags.FlatHasData | Flags.FastSync | Flags.TreeSyncAllowed, FlatLayout.FlatInTrie, 32.GiB,
            new OneLoggerLogManager(new ILogger(testLogger)), historyEnabled: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Policy.ShouldTurnOnFlatDb(), Is.True);
            Assert.That(testLogger.LogList, Has.Some.Contains("Use Flat instead. This node already has flat state"));
            Assert.That(testLogger.LogList, Has.None.Contains("SnapSync"));
        }
    }

    [TestCase(FlatLayout.Flat, true)]
    [TestCase(FlatLayout.FlatInTrie, false)]
    public void Xdc_tree_sync_runs_on_supported_layouts(FlatLayout layout, bool historyEnabled) =>
        Assert.That(CreateSetup(Flags.Enabled | Flags.FastSync | Flags.TreeSyncAllowed, layout, 32.GiB, LimboLogs.Instance, historyEnabled: historyEnabled).Policy.ShouldTurnOnFlatDb(), Is.True);

    [Test]
    public void Ignored_repair_that_dropped_the_state_pointer_is_not_offered_disabling_flat()
    {
        // OnRepair=Ignore keeps the repaired SST files, so the probe would refuse Enabled=false on the next start.
        InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(() => CreateSetup(
            Flags.Enabled | Flags.Repaired | Flags.FlatDataKeys | Flags.FastSync, FlatLayout.Flat, 32.GiB, LimboLogs.Instance,
            onRepair: FlatDbOnRepair.Ignore, sstFiles: ["000001.sst"]))!;

        Assert.That(ex.Message, Does.Contain("holds no state").And.Not.Contain("FlatDb.Enabled"));
    }

    // The DB layer roots a relative BaseDbPath at the executing directory; the probe must resolve it the same way.
    [TestCase("/data")]
    [TestCase("nethermind_db/mainnet")]
    public void Disabling_flat_on_an_existing_flat_db_is_refused(string baseDbPath)
    {
        InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(() => CreatePolicy(
            enabled: false,
            importFromPruning: false,
            flatHasData: false,
            patriciaHasData: false,
            layout: FlatLayout.Flat,
            availableMemoryBytes: 32.GiB,
            logManager: LimboLogs.Instance,
            sstFiles: ["state.sst"],
            baseDbPath: baseDbPath))!;

        Assert.That(ex.Message, Does.Contain("FlatDb.Enabled").And.Contain("existing"));
    }

    // RocksDB writes CURRENT when opening an empty DB, so a flat directory without SST files holds no state.
    [Test]
    public void Disabling_flat_with_an_empty_flat_directory_stays_on_patricia() =>
        Assert.That(CreatePolicy(enabled: false, importFromPruning: false, flatHasData: false, patriciaHasData: false,
            layout: FlatLayout.Flat, availableMemoryBytes: 32.GiB, logManager: LimboLogs.Instance, sstFiles: []).ShouldTurnOnFlatDb(), Is.False);

    [Test]
    public void Existing_flat_with_fast_sync_and_no_snap_keeps_serving()
    {
        TestLogger testLogger = new();
        FlatStateActivationPolicy policy = CreatePolicy(
            enabled: true,
            importFromPruning: false,
            flatHasData: true,
            patriciaHasData: false,
            layout: FlatLayout.Flat,
            availableMemoryBytes: 32.GiB,
            logManager: new OneLoggerLogManager(new ILogger(testLogger)),
            fastSync: true,
            snapSync: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.ShouldTurnOnFlatDb(), Is.True);
            Assert.That(testLogger.LogList.Any(static l => l.Contains("SnapSync=false") && l.Contains("already has flat state")), Is.True);
        }
    }

    [TestCase(Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, false, true, Description = "Starts migrating")]
    [TestCase(Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData | Flags.FastSync, false, true, Description = "Starts migrating, fast without snap")]
    [TestCase(Flags.MigrateFromPruningTrieState, false, false, Description = "Nothing to migrate on a fresh node")]
    [TestCase(Flags.Migrating | Flags.FlatHasData | Flags.PatriciaHasData, false, true, Description = "A restart keeps migrating without the flag")]
    [TestCase(Flags.Migrating | Flags.FlatHasData | Flags.PatriciaHasData, true, true, Description = "A restart keeps migrating with the trie node log")]
    public void Migrating_from_patricia_runs_on_flat_and_records_the_start(Flags flags, bool trieNodeLogEnabled, bool expectMigrating)
    {
        PolicySetup setup = CreateSetup(flags | Flags.Enabled, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, trieNodeLogEnabled: trieNodeLogEnabled);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Policy.ShouldTurnOnFlatDb(), Is.True);
            Assert.That(BasePersistence.ReadMigrationCursor(setup.FlatDb.GetColumnDb(FlatDbColumns.Metadata)), expectMigrating ? Is.EqualTo(MigrationCursor.Start) : Is.Null);
        }
    }

    [TestCase(Flags.MigrateFromPruningTrieState | Flags.FlatDataKeys, FlatLayout.Flat, false, "leftover data", Description = "Leftover flat data")]
    [TestCase(Flags.MigrateFromPruningTrieState, FlatLayout.PreimageFlat, false, "Layout=PreimageFlat", Description = "Preimage layout")]
    [TestCase(Flags.MigrateFromPruningTrieState, FlatLayout.Flat, true, "HistoryEnabled", Description = "Flat history")]
    [TestCase(Flags.Migrating | Flags.FlatHasData, FlatLayout.Flat, true, "HistoryEnabled", Description = "Flat history on a restart")]
    public void Migrating_from_patricia_refuses_what_it_cannot_serve(Flags flags, FlatLayout layout, bool historyEnabled, string expected)
    {
        SpyFlatColumnsDb flatDb = new();

        InvalidConfigurationException ex = Assert.Throws<InvalidConfigurationException>(() => CreateSetup(flags | Flags.Enabled | Flags.PatriciaHasData, layout, 32.GiB,
            LimboLogs.Instance, historyEnabled: historyEnabled, flatDb: flatDb))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex.Message, Does.Contain(expected));
            Assert.That(BasePersistence.ReadMigrationCursor(flatDb.GetColumnDb(FlatDbColumns.Metadata)), flags.HasFlag(Flags.Migrating) ? Is.Not.Null : Is.Null,
                "a refused start records nothing");
        }
    }

    private static FlatStateActivationPolicy CreatePolicy(
        bool enabled, bool importFromPruning, bool flatHasData, bool patriciaHasData,
        FlatLayout layout, long availableMemoryBytes, ILogManager logManager, bool wipedForSync = false,
        bool fastSync = false, bool snapSync = false, string[]? sstFiles = null, string baseDbPath = "/data", bool historyEnabled = false)
    {
        Flags flags = (enabled ? Flags.Enabled : Flags.None)
            | (importFromPruning ? Flags.ImportFromPruningTrieState : Flags.None)
            | (flatHasData ? Flags.FlatHasData : Flags.None)
            | (patriciaHasData ? Flags.PatriciaHasData : Flags.None)
            | (wipedForSync ? Flags.WipedForSync : Flags.None)
            | (fastSync ? Flags.FastSync : Flags.None)
            | (snapSync ? Flags.SnapSync : Flags.None);
        return CreateSetup(flags, layout, availableMemoryBytes, logManager, historyEnabled: historyEnabled, sstFiles: sstFiles, baseDbPath: baseDbPath).Policy;
    }

    [TestCase(DiagnosticMode.ReadOnlyDb)]
    [TestCase(DiagnosticMode.RpcDb)]
    public void Diagnostic_overlay_requires_atomic_writes_only_for_active_flat_snap(DiagnosticMode diagnosticMode)
    {
        const Flags flat = Flags.Enabled | Flags.FastSync | Flags.SnapSync;
        Assert.Throws<InvalidConfigurationException>(() => CreateSetup(flat, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, diagnosticMode: diagnosticMode));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CreateSetup(flat, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, diagnosticMode: diagnosticMode, syncEnabled: false).Policy.ShouldTurnOnFlatDb(), Is.True);
            Assert.That(CreateSetup(flat | Flags.PatriciaHasData, FlatLayout.Flat, 32.GiB, LimboLogs.Instance, diagnosticMode: diagnosticMode).Policy.ShouldTurnOnFlatDb(), Is.False);
        }
    }

    private readonly record struct PolicySetup(FlatStateActivationPolicy Policy, SpyFlatColumnsDb FlatDb);

    private static PolicySetup CreateSetup(Flags flags, FlatLayout layout, long availableMemoryBytes, ILogManager logManager,
        FlatDbOnRepair onRepair = FlatDbOnRepair.Resync, bool historyEnabled = false, HistoryRetentionMode historyRetention = HistoryRetentionMode.None,
        string[]? sstFiles = null, string baseDbPath = "/data", SpyFlatColumnsDb? flatDb = null, bool trieNodeLogEnabled = false,
        DiagnosticMode diagnosticMode = default, bool syncEnabled = true)
    {
        IFlatDbConfig flatDbConfig = Substitute.For<IFlatDbConfig>();
        flatDbConfig.MigrateFromPruningTrieState.Returns(flags.HasFlag(Flags.MigrateFromPruningTrieState));
        flatDbConfig.TrieNodeLogEnabled.Returns(trieNodeLogEnabled);
        flatDbConfig.Enabled.Returns(flags.HasFlag(Flags.Enabled));
        flatDbConfig.HistoryEnabled.Returns(historyEnabled);
        flatDbConfig.HistoryRetention.Returns(historyRetention);
        flatDbConfig.ImportFromPruningTrieState.Returns(flags.HasFlag(Flags.ImportFromPruningTrieState));
        flatDbConfig.Layout.Returns(layout);
        flatDbConfig.OnRepair.Returns(onRepair);

        flatDb ??= new() { WasRepairedOnOpen = flags.HasFlag(Flags.Repaired) };
        if ((flags & (Flags.FlatHasData | Flags.FlatHasGenesis)) != 0)
            new RocksDbPersistence(flatDb, LimboLogs.Instance, NullTrieNodeLog.Instance).CreateWriteBatch(StateId.PreGenesis, new StateId(flags.HasFlag(Flags.FlatHasData) ? 1UL : 0UL, Keccak.Zero), WriteFlags.None).Dispose();
        if (flags.HasFlag(Flags.WipedForSync))
            MarkWipedForSync(flatDb);
        if (flags.HasFlag(Flags.FlatDataKeys))
            flatDb.GetColumnDb(FlatDbColumns.Storage).Set([1], [1]);
        if (flags.HasFlag(Flags.Migrating))
            BasePersistence.WriteMigrationCursor(flatDb.GetColumnDb(FlatDbColumns.Metadata), MigrationCursor.Start);
        flatDb.Events.Clear();

        MemDb patriciaDb = new();
        if (flags.HasFlag(Flags.PatriciaHasData))
            patriciaDb.Set([1], [1]);

        ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
        syncConfig.FastSync.Returns(flags.HasFlag(Flags.FastSync));
        syncConfig.SnapSync.Returns(flags.HasFlag(Flags.SnapSync));
        syncConfig.SynchronizationEnabled.Returns(syncEnabled);

        IInitConfig initConfig = Substitute.For<IInitConfig>();
        initConfig.BaseDbPath.Returns(baseDbPath);
        initConfig.DiagnosticMode.Returns(diagnosticMode);
        IDirectory directory = Substitute.For<IDirectory>();
        string flatPath = DbOnTheRocks.GetFullDbPath(DbNames.Flat, baseDbPath);
        directory.EnumerateFiles(Arg.Any<string>(), "*.sst").Returns(call =>
            sstFiles is not null && call.ArgAt<string>(0) == flatPath
                ? sstFiles
                : throw new DirectoryNotFoundException(call.ArgAt<string>(0)));
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.Directory.Returns(directory);

        FlatStateActivationPolicy policy = new(
            flatDbConfig,
            new TestHardwareInfo(availableMemoryBytes),
            new Lazy<IColumnsDb<FlatDbColumns>>(() => flatDb),
            new Lazy<IDb>(() => patriciaDb),
            syncConfig,
            initConfig,
            fileSystem,
            logManager,
            flags.HasFlag(Flags.TreeSyncAllowed) ? new XdcFlatTreeSyncSupport(flatDbConfig) : NoFlatTreeSyncSupport.Instance);

        return new PolicySetup(policy, flatDb);
    }
}
