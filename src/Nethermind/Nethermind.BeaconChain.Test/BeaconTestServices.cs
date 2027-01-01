// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.SyncCommittee;
using System.Net;
using System.Runtime.CompilerServices;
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
using Nethermind.BeaconChain.Test.Engine;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using NSubstitute;

namespace Nethermind.BeaconChain.Test;

/// <summary>Builds beacon services with only the dependencies a test cares about; the rest get fresh, inert instances.</summary>
internal static class BeaconTestServices
{
    /// <summary>Mainnet without its Gloas fork, for tests of the Fulu-era chain that must never cross into Gloas.</summary>
    public static BeaconChainSpec MainnetWithoutGloas { get; } = BeaconChainSpec.Mainnet with
    {
        Forks = [.. BeaconChainSpec.Mainnet.Forks.Where(static fork => fork.Epoch < BeaconChainSpec.Mainnet.GloasForkEpoch)],
        GloasForkEpoch = Presets.FarFutureEpoch,
    };

    /// <summary>A schedule in which every slot is Fulu, the shape tests store blocks and columns in unless they pass a spec.</summary>
    public static BeaconChainSpec FuluSpec { get; } = MainnetWithoutGloas with { FuluForkEpoch = 0 };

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

    private sealed record GossipRouterParts(GossipConsumerStub Consumer, GossipSeen Seen);

    private static readonly ConditionalWeakTable<GossipRouter, GossipRouterParts> GossipParts = [];

    private static GossipRouterParts Parts(GossipRouter router) => GossipParts.GetValue(router, static _ => throw new InvalidOperationException("The router was not made by CreateGossipRouter."));

    /// <summary>The consumer a router made by <see cref="CreateGossipRouter"/> hands its messages to.</summary>
    public static GossipConsumerStub Consumer(this GossipRouter router) => Parts(router).Consumer;

    /// <summary>The seen messages a router made by <see cref="CreateGossipRouter"/> checks against.</summary>
    public static GossipSeen Seen(this GossipRouter router) => Parts(router).Seen;

    /// <summary>A router over an empty store whose default <paramref name="headers"/> has no fork-choice snapshot, so no block header verifies.</summary>
    /// <remarks>Its consumer, read by <see cref="Consumer"/>, takes every message until a test gives it a target.</remarks>
    public static GossipRouter CreateGossipRouter(BeaconChainSpec spec, SlotClock clock, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null, ILogManager? logManager = null, Func<string, ITopic>? getTopic = null)
    {
        logManager ??= LimboLogs.Instance;
        failedBlocks ??= new FailedBlockRoots();
        GossipConsumerStub consumer = new();
        GossipSeen seen = new(clock);
        store ??= CreateBeaconChainStore(spec: spec);
        headers ??= new ColumnGossipRouter(spec, clock, logManager);
        GossipRules rules = new(clock, logManager, store, status ?? new BeaconChainStatusHolder(spec, Timestamper.Default), failedBlocks);
        Lazy<IGossipConsumer> lazyConsumer = new(consumer);
        BeaconBlockGossipHandler blocks = new(spec, store, headers, seen, rules, lazyConsumer);
        AggregateGossipHandler aggregates = new(spec, clock, headers, seen, rules, lazyConsumer);
        AttesterSlashingGossipHandler slashings = new(spec, clock, seen, lazyConsumer);
        GossipRouter router = new(spec, logManager, blocks, blocks, aggregates, aggregates, slashings, slashings,
            new ExecutionPayloadEnvelopeGossipHandler(spec, clock, logManager, store, failedBlocks, seen, rules, lazyConsumer),
            new PayloadAttestationGossipHandler(spec, clock, seen, rules, lazyConsumer),
            seen,
            new Lazy<IBeaconP2P>(new StubBeaconP2P(getTopic ?? (static _ => new GossipDigestWindowTests.SilentTopic()))));
        GossipParts.Add(router, new GossipRouterParts(consumer, seen));
        return router;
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
        GossipRouter gossipRouter,
        BeaconChainStatusHolder statusHolder,
        ILogManager logManager,
        IBeaconP2P? p2p = null,
        BeaconDiscovery? discovery = null,
        ColumnGossipRouter? columnRouter = null,
        DataColumnSidecarPool? columnPool = null,
        ExecutionPayloadEnvelopePool? envelopePool = null,
        HeadSnapshotHolder? headSnapshots = null,
        ColumnBackfill? columnBackfill = null,
        ExecutionPayloadArrivals? payloadArrivals = null)
    {
        discovery ??= new BeaconDiscovery(config, spec, store, new RangeSyncTests.FixedIPResolver(IPAddress.Loopback), Timestamper.Default, logManager);
        columnPool ??= CreateDataColumnSidecarPool();
        headSnapshots ??= new HeadSnapshotHolder();
        LocalMetadataSource metadata = new();
        SyncCommitteePool syncCommittees = new(slotClock);
        ProposerPreparations preparations = new(slotClock);
        BlockAttestationPool blockAttestations = new(spec, slotClock, preparations);
        PayloadAttestationPool payloadAttestations = new(slotClock, preparations);
        CommitteeCacheLru committees = new();
        EngineDriver engineDriver = TestEngineDriver.Create(new ExternalClDetector(config, new Lazy<IEngineRpcModule>(Substitute.For<IEngineRpcModule>()), logManager));
        SingleAttestationValidator attestations = new(spec, slotClock, headSnapshots, new PubkeyCache(), committees, new FailedBlockRoots(), new AttestationPool(slotClock));
        return new(config, spec, store, importerFactory, engine, peerManager, rangeSync, slotClock, gossipRouter, gossipRouter.Seen(), payloadArrivals ?? new ExecutionPayloadArrivals(slotClock), statusHolder, logManager,
            p2p ?? Substitute.For<IBeaconP2P>(),
            discovery,
            columnRouter ?? new ColumnGossipRouter(spec, slotClock, logManager),
            columnPool,
            envelopePool ?? CreateExecutionPayloadEnvelopePool(store),
            headSnapshots,
            columnBackfill ?? new ColumnBackfill(store, columnPool, rangeSync, peerManager, slotClock, spec, statusHolder, new DiscoveryNodeCustodySource(discovery), logManager),
            new ForkChoiceSnapshotHolder(),
            new AttestationSubnets(spec, gossipRouter, new AttestationGossipHandler(attestations, new Lazy<IGossipConsumer>(gossipRouter.Consumer())), metadata, discovery, headSnapshots, committees, logManager),
            new SyncCommitteeSubnets(gossipRouter, new SyncCommitteeValidator(spec, slotClock, headSnapshots, syncCommittees), metadata, discovery, preparations, logManager),
            new BeaconBlockProducer(spec, engineDriver, new PubkeyCache(), preparations, new ProposerLookaheadHolder(), blockAttestations, syncCommittees, logManager),
            blockAttestations,
            new GloasBlockProducer(spec, engineDriver, new PubkeyCache(), preparations, new ProposerLookaheadHolder(), blockAttestations, payloadAttestations, syncCommittees, store, new BlocksConfig(), logManager),
            payloadAttestations);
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
