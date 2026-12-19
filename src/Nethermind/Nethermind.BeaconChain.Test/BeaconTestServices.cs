// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.Types;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using NSubstitute;

namespace Nethermind.BeaconChain.Test;

/// <summary>Builds beacon services with only the dependencies a test cares about; the rest get fresh, inert instances.</summary>
internal static class BeaconTestServices
{
    /// <summary>A schedule in which every slot is Fulu, the shape tests store blocks and columns in unless they pass a spec.</summary>
    public static BeaconChainSpec FuluSpec { get; } = BeaconChainSpec.Mainnet with { FuluForkEpoch = 0, GloasForkEpoch = Presets.FarFutureEpoch };

    /// <summary>A clock stopped at genesis: every stored block is within the block serve window.</summary>
    public static SlotClock GenesisClock(BeaconChainSpec spec) =>
        new(spec, new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)spec.GenesisTime).UtcDateTime));

    /// <summary>A pool held in memory only, or, given a <paramref name="store"/>, one persisting there whose writes run on the caller by default.</summary>
    public static DataColumnSidecarPool CreateDataColumnSidecarPool(int? capacity = null, BeaconChainStore? store = null, SlotClock? clock = null,
        IBeaconChainStatusSource? status = null, ILogManager? logManager = null, IColumnWriteScheduler? storeWriter = null, IBeaconChainConfig? config = null)
    {
        config ??= new BeaconChainConfig();
        if (capacity is not null) config.DataColumnSidecarPoolCapacity = capacity.Value;
        IDataColumnSidecarPersistence persistence = store is null
            ? new MemoryOnlyDataColumnSidecars(config)
            : new StoredDataColumnSidecars(store, clock ?? GenesisClock(FuluSpec), status ?? new BeaconChainStatusHolder(FuluSpec, Timestamper.Default),
                logManager ?? LimboLogs.Instance, storeWriter ?? InlineColumnWriteScheduler.Instance, config);
        return new(persistence, config);
    }

    public static IExecutionPayloadEnvelopePool CreateMemoryExecutionPayloadEnvelopePool(int? capacity = null)
    {
        BeaconChainConfig config = new();
        if (capacity is not null) config.ExecutionPayloadEnvelopePoolCapacity = capacity.Value;
        return new MemoryExecutionPayloadEnvelopePool(config);
    }

    public static ExecutionPayloadEnvelopePool CreateExecutionPayloadEnvelopePool(BeaconChainStore? store = null, IBeaconChainStatusSource? status = null, ILogManager? logManager = null) =>
        new(store ?? CreateBeaconChainStore(), status ?? new BeaconChainStatusHolder(FuluSpec, Timestamper.Default), logManager ?? LimboLogs.Instance);

    public static BeaconChainStore CreateBeaconChainStore(IColumnsDb<BeaconChainDbColumns>? db = null, BeaconChainSpec? spec = null) =>
        new(db ?? new MemColumnsDb<BeaconChainDbColumns>(), spec ?? FuluSpec);

    /// <summary>A store holding a minimal block for <paramref name="slot"/> under <paramref name="blockRoot"/>, so votes naming that root pass the known-block rule.</summary>
    public static BeaconChainStore CreateStoreHolding(BeaconChainSpec spec, Hash256 blockRoot, ulong slot)
    {
        BeaconChainStore store = CreateBeaconChainStore(spec: spec);
        store.PutForkedBlock(blockRoot, spec.IsGloasSlot(slot)
            ? new ForkedSignedBeaconBlock.OfGloas(SignedBeaconBlockBuilders.CreateMinimalGloasBlock(slot))
            : new ForkedSignedBeaconBlock.OfFulu(SignedBeaconBlockBuilders.CreateMinimalBlock(slot)));
        return store;
    }

    /// <summary>A router over an empty store whose default <paramref name="headers"/> has no fork-choice snapshot, so no block header verifies.</summary>
    public static GossipRouter CreateGossipRouter(BeaconChainSpec spec, SlotClock clock, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null, ILogManager? logManager = null, Func<string, ITopic>? getTopic = null)
    {
        logManager ??= LimboLogs.Instance;
        failedBlocks ??= new FailedBlockRoots();
        return new(spec, clock, logManager, store ?? CreateBeaconChainStore(spec: spec), status ?? new BeaconChainStatusHolder(spec, Timestamper.Default), failedBlocks,
            headers ?? new ColumnGossipRouter(spec, clock, logManager),
            new Lazy<IBeaconP2P>(new StubBeaconP2P(getTopic ?? (static _ => new GossipDigestWindowTests.SilentTopic()))));
    }

    /// <summary>Adds the attester slashing topics to <paramref name="router"/>, with a worker that only tells <paramref name="onQueued"/> of each queued slashing.</summary>
    public static AttesterSlashings AddAttesterSlashings(IGossipRouter router, Action onQueued) =>
        new(router, CreateWorker(_ => { onQueued(); return true; }), new PubkeyCache(), LimboLogs.Instance);

    /// <summary>Adds the aggregate topics to <paramref name="router"/>, with a worker that only tells <paramref name="onQueued"/> of each queued aggregate.</summary>
    public static AggregateAttestations AddAggregateAttestations(IGossipRouter router, Action onQueued, BeaconChainSpec spec, SlotClock clock, BeaconChainStore store,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null) =>
        AddAggregateAttestations(router, CreateWorker(_ => { onQueued(); return true; }), new PubkeyCache(), spec, clock, store, failedBlocks, headers);

    /// <summary>Adds the aggregate topics to <paramref name="router"/>; the default <paramref name="headers"/> has no fork-choice snapshot.</summary>
    public static AggregateAttestations AddAggregateAttestations(IGossipRouter router, IBeaconSyncOrchestrator orchestrator, PubkeyCache pubkeys, BeaconChainSpec spec,
        SlotClock clock, BeaconChainStore store, FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null) =>
        new(router, orchestrator, pubkeys, new CommitteeCacheLru(), spec, clock, store, failedBlocks ?? new FailedBlockRoots(), headers ?? new ColumnGossipRouter(spec, clock, LimboLogs.Instance), LimboLogs.Instance);

    /// <summary>Aggregates on a router and a worker that do nothing, for tests that call <see cref="AggregateAttestations.Apply(IForkChoiceState, SignedAggregateAndProof)"/> themselves.</summary>
    public static AggregateAttestations CreateAggregateAttestations(BeaconChainSpec spec, PubkeyCache pubkeys) =>
        AddAggregateAttestations(Substitute.For<IGossipRouter>(), Substitute.For<IBeaconSyncOrchestrator>(), pubkeys, spec, GenesisClock(spec), CreateBeaconChainStore());

    /// <summary>A worker whose <see cref="IBeaconSyncOrchestrator.QueueWork"/> gives the work to <paramref name="queue"/> and returns its answer.</summary>
    public static IBeaconSyncOrchestrator CreateWorker(Func<Action<IForkChoiceState>, bool> queue)
    {
        IBeaconSyncOrchestrator orchestrator = Substitute.For<IBeaconSyncOrchestrator>();
        orchestrator.QueueWork(Arg.Any<Action<IForkChoiceState>>(), Arg.Any<ulong>()).Returns(call => queue(call.Arg<Action<IForkChoiceState>>()));
        return orchestrator;
    }

    /// <summary>The keys of <paramref name="validators"/>.</summary>
    public static PubkeyCache CreatePubkeys(Validator[] validators)
    {
        PubkeyCache pubkeys = new();
        pubkeys.Build(validators);
        return pubkeys;
    }

    /// <summary>An orchestrator whose networking components, unless given, never start: no peer id and no custody.</summary>
    public static BeaconSyncOrchestrator CreateBeaconSyncOrchestrator(
        IBeaconChainConfig config,
        BeaconChainSpec spec,
        BeaconChainStore store,
        IBlockImporterFactory importerFactory,
        IEngineDriver engine,
        IBeaconPeerManager peerManager,
        RangeSync rangeSync,
        SlotClock slotClock,
        IGossipRouter gossipRouter,
        BeaconChainStatusHolder statusHolder,
        ILogManager logManager,
        IBeaconP2P? p2p = null,
        BeaconDiscovery? discovery = null,
        ColumnGossipRouter? columnRouter = null,
        DataColumnSidecarPool? columnPool = null,
        ExecutionPayloadEnvelopePool? envelopePool = null,
        HeadSnapshotHolder? headSnapshots = null,
        ColumnBackfill? columnBackfill = null)
    {
        discovery ??= new BeaconDiscovery(config, spec, store, new RangeSyncTests.FixedIPResolver(IPAddress.Loopback), Timestamper.Default, logManager);
        columnPool ??= CreateDataColumnSidecarPool();
        headSnapshots ??= new HeadSnapshotHolder();
        return new(config, spec, store, importerFactory, engine, peerManager, rangeSync, slotClock, gossipRouter, statusHolder, logManager,
            p2p ?? Substitute.For<IBeaconP2P>(),
            discovery,
            columnRouter ?? new ColumnGossipRouter(spec, slotClock, logManager),
            columnPool,
            envelopePool ?? CreateExecutionPayloadEnvelopePool(store),
            headSnapshots,
            columnBackfill ?? new ColumnBackfill(store, columnPool, rangeSync, peerManager, slotClock, spec, statusHolder, new DiscoveryNodeCustodySource(discovery), logManager),
            new ForkChoiceSnapshotHolder());
    }
}

/// <summary>Gives the topics <paramref name="getTopic"/> makes, in place of a started P2P host.</summary>
internal sealed class StubBeaconP2P(Func<string, ITopic> getTopic) : IBeaconP2P
{
    public PeerId? LocalPeerId => null;
    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public ITopic GetTopic(string topicId) => getTopic(topicId);
    public void Publish(string topicId, byte[] data) { }
}
