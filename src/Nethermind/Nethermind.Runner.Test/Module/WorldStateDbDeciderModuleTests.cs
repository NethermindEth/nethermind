// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Runner.Test.Module;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class WorldStateDbDeciderModuleTests
{
    [Flags]
    public enum Flags
    {
        None = 0,
        Enabled = 1,
        FlatHasData = 2,
        ImportFromPruningTrieState = 4,
        PatriciaHasData = 8,
        MigrateFromPruningTrieState = 16
    }

    // Mirrors the 5 branches in FlatStateActivationPolicy at the full DI container level.
    [TestCase(Flags.None, false, Description = "Flat disabled → patricia")]
    [TestCase(Flags.Enabled | Flags.FlatHasData, true, Description = "Flat has committed state → flat")]
    [TestCase(Flags.Enabled | Flags.ImportFromPruningTrieState, true, Description = "ImportFromPruningTrieState → flat")]
    [TestCase(Flags.Enabled | Flags.PatriciaHasData, false, Description = "Patricia has data → patricia")]
    [TestCase(Flags.Enabled, true, Description = "Fresh node, flat enabled → flat")]
    [TestCase(Flags.Enabled | Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, true, Description = "Migrating from patricia → flat")]
    public void State_services_resolve_to_the_selected_backend(Flags flags, bool expectFlat)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Intercept<IFlatDbConfig>((cfg) =>
            {
                cfg.Enabled = flags.HasFlag(Flags.Enabled);
                cfg.ImportFromPruningTrieState = flags.HasFlag(Flags.ImportFromPruningTrieState);
                cfg.MigrateFromPruningTrieState = flags.HasFlag(Flags.MigrateFromPruningTrieState);
            })
            .Build();

        // Populate DBs before FlatStateActivationPolicy is evaluated.
        // The policy is a lazy singleton — it's only constructed when IWorldStateManager is first resolved.
        if (flags.HasFlag(Flags.FlatHasData))
            WriteFlatCurrentState(container, 1);

        if (flags.HasFlag(Flags.PatriciaHasData))
            container.ResolveKeyed<IDb>(DbNames.State).Set(Bytes.FromHexString("0000000000000001"), [1]);

        IWorldStateManager worldStateManager = container.Resolve<IWorldStateManager>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(worldStateManager is FlatWorldStateManager, Is.EqualTo(expectFlat));
            Assert.That(container.Resolve<ISnapStateServer>() is SnapFlatStateServer, Is.EqualTo(expectFlat));
        }
    }

    [TestCase(true, FullPruningTrigger.StateDbSize, 1, Description = "Flat + automatic trigger → warns once")]
    [TestCase(true, FullPruningTrigger.Manual, 0, Description = "Flat + Manual → silent")]
    [TestCase(false, FullPruningTrigger.StateDbSize, 0, Description = "Patricia + automatic trigger → silent")]
    public void Ignored_full_prune_warning_fires_only_on_flat_with_automatic_trigger(bool flatEnabled, FullPruningTrigger trigger, int expectedWarnings)
    {
        TestLogger testLogger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ILogManager>(new OneLoggerLogManager(new(testLogger)))
            .Intercept<IFlatDbConfig>((cfg) => cfg.Enabled = flatEnabled)
            .Intercept<IPruningConfig>((cfg) => { cfg.FullPruningTrigger = trigger; cfg.Mode = PruningMode.Memory; })
            .Build();

        container.Resolve<IWorldStateManager>();

        Assert.That(testLogger.LogList.Count(l => l.Contains("ignored on the Flat backend")), Is.EqualTo(expectedWarnings));
    }

    [Flags]
    public enum PointerSeed
    {
        None = 0,
        BlockInfosEntry = 1,
    }

    [TestCase(Flags.None, PointerSeed.None, null, Description = "Patricia, nothing stored → null")]
    [TestCase(Flags.None, PointerSeed.BlockInfosEntry, 936ul, Description = "Patricia reads the BlockInfos pointer")]
    [TestCase(Flags.Enabled | Flags.FlatHasData, PointerSeed.None, 1ul, Description = "Flat reads its persisted CurrentState")]
    [TestCase(Flags.Enabled, PointerSeed.BlockInfosEntry, null, Description = "Flat ignores the BlockInfos entry (PreGenesis → null)")]
    [TestCase(Flags.Enabled | Flags.ImportFromPruningTrieState, PointerSeed.BlockInfosEntry, 936ul, Description = "Import mode falls back to the trie pointer while flat is empty")]
    [TestCase(Flags.Enabled | Flags.MigrateFromPruningTrieState | Flags.PatriciaHasData, PointerSeed.BlockInfosEntry, 936ul, Description = "A starting migration falls back to the trie pointer while flat is empty")]
    public void IStateBoundary_ReadsBackendPointer(Flags flags, PointerSeed seed, ulong? expected)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Intercept<IFlatDbConfig>((cfg) =>
            {
                cfg.Enabled = flags.HasFlag(Flags.Enabled);
                cfg.ImportFromPruningTrieState = flags.HasFlag(Flags.ImportFromPruningTrieState);
                cfg.MigrateFromPruningTrieState = flags.HasFlag(Flags.MigrateFromPruningTrieState);
            })
            .Build();

        if (flags.HasFlag(Flags.FlatHasData))
            WriteFlatCurrentState(container, 1);
        if (flags.HasFlag(Flags.PatriciaHasData))
            container.ResolveKeyed<IDb>(DbNames.State).Set(Bytes.FromHexString("0000000000000001"), [1]);
        if (seed.HasFlag(PointerSeed.BlockInfosEntry))
            // The block tree's long-standing best-persisted-state key: 16 zero bytes.
            container.ResolveKeyed<IDb>(DbNames.BlockInfos).Set(new byte[16], Rlp.Encode(936UL));

        IStateBoundary boundary = container.Resolve<IStateBoundary>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(boundary.BestPersistedState, Is.EqualTo(expected));
            Assert.That(boundary.BestPersistedStateRoot, Is.EqualTo(flags.HasFlag(Flags.FlatHasData) ? FlatStateRoot : (ValueHash256?)null));
        }
        // IStateBoundary is injected into BlockTree's constructor; resolving the tree proves the
        // graph stays cycle-free (the full IWorldStateManager graph would resolve the tree back).
        Assert.DoesNotThrow(() => container.Resolve<IBlockTree>());
    }

    [Test]
    public void Migrating_node_reads_the_patricia_trie_state_through_flat_persistence_and_refuses_verification()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Intercept<IFlatDbConfig>(static cfg =>
            {
                cfg.Enabled = true;
                cfg.MigrateFromPruningTrieState = true;
            })
            .Build();
        StateTree patricia = new(new RawScopedTrieStore(new NodeStorage(container.ResolveKeyed<IDb>(DbNames.State))), LimboLogs.Instance);
        Account account = TestItem.GenerateIndexedAccount(1);
        patricia.Set(TestItem.AddressA, account);
        patricia.Commit();

        IWorldStateManager worldStateManager = container.Resolve<IWorldStateManager>();
        Assert.That(worldStateManager, Is.TypeOf<FlatWorldStateManager>());
        IPersistence persistence = container.Resolve<IPersistence>();
        // As HalfPathMigrator.PointAtHeadOnFirstStart does: the empty flat DB points at the trie state.
        persistence.CreateWriteBatch(StateId.PreGenesis, new StateId(1, patricia.RootHash)).Dispose();

        using ReadOnlySnapshotBundle bundle = new(new SnapshotPooledList(0), persistence.CreateReader(), recordDetailedMetrics: false,
            PersistedSnapshotStack.Empty(), bufferPin: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bundle.GetAccount(TestItem.AddressA), Is.EqualTo(account));
            Assert.That(worldStateManager.VerifyTrie(Build.A.BlockHeader.TestObject, CancellationToken.None), Is.False, "verification is refused while migrating");
            Assert.That(container.Resolve<FlatTrieVerifier>().Stats, Is.EqualTo(default(FlatTrieVerifier.VerificationStats)), "nothing is verified");
        }
    }

    // Format: 8-byte big-endian block number + 32-byte state root (matches BasePersistence encoding).
    private static readonly ValueHash256 FlatStateRoot = TestItem.KeccakA.ValueHash256;

    private static void WriteFlatCurrentState(IContainer container, ulong blockNumber)
    {
        IDb metadataDb = container.Resolve<IColumnsDb<FlatDbColumns>>().GetColumnDb(FlatDbColumns.Metadata);
        byte[] value = new byte[8 + 32];
        BinaryPrimitives.WriteUInt64BigEndian(value, blockNumber);
        FlatStateRoot.Bytes.CopyTo(value.AsSpan(8));
        metadataDb.Set(Keccak.Compute("CurrentState").BytesToArray(), value);
    }
}
