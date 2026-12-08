// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Diagnostics;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using NSubstitute;
using static Nethermind.BeaconChain.Test.Engine.TestEngineDriver;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;
using IIPResolver = Nethermind.Network.IIPResolver;
using INetworkStorage = Nethermind.Network.INetworkStorage;
using NetworkStorage = Nethermind.Network.NetworkStorage;

namespace Nethermind.BeaconChain.Test;

/// <summary>Builds beacon services with only the dependencies a test cares about; the rest get fresh, inert instances.</summary>
internal static class BeaconTestServices
{
    /// <summary>A schedule in which every slot is Fulu, the shape tests store blocks and columns in unless they pass a spec.</summary>
    public static BeaconChainSpec FuluSpec { get; } = BeaconChainSpec.Mainnet with { FuluForkEpoch = 0, GloasForkEpoch = Presets.FarFutureEpoch };

    /// <summary>A clock stopped at genesis: every stored block is within the block serve window.</summary>
    public static SlotClock GenesisClock(BeaconChainSpec spec) =>
        new(spec, new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)spec.GenesisTime).UtcDateTime));

    /// <summary>A clock far past every stored slot: column ranges are neither cut short nor inside the column serve window.</summary>
    public static SlotClock FarFutureClock(BeaconChainSpec spec) => new(spec, new ManualTimestamper(DateTime.MaxValue));

    /// <summary>A pool held in memory only, or, given a <paramref name="store"/>, one persisting there whose writes run on the caller by default.</summary>
    public static DataColumnSidecarPool CreateDataColumnSidecarPool(int? capacity = null, BeaconChainStore? store = null, SlotClock? clock = null,
        IBeaconChainStatusSource? status = null, ILogManager? logManager = null, IColumnWriteQueue? storeWriter = null, IBeaconChainConfig? config = null)
    {
        config ??= new BeaconChainConfig();
        if (capacity is not null) config.DataColumnSidecarPoolCapacity = capacity.Value;
        IDataColumnSidecarPersistence persistence = store is null
            ? new MemoryOnlyDataColumnSidecars(config)
            : new StoredDataColumnSidecars(store, clock ?? GenesisClock(FuluSpec), status ?? new BeaconChainStatusHolder(FuluSpec, Timestamper.Default),
                logManager ?? LimboLogs.Instance, storeWriter ?? InlineColumnWriteQueue.Instance, config);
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

    public static LocalMetadataSource CreateLocalMetadataSource(IBeaconChainConfig? config = null, BeaconChainStore? store = null) =>
        new(config ?? new BeaconChainConfig(), store ?? CreateBeaconChainStore());

    public static CommitteeCacheLru CreateCommitteeCacheLru(int capacity = CommitteeCacheLru.DefaultCapacity) => new(capacity);

    public static BeaconChainStore CreateBeaconChainStore(IColumnsDb<BeaconChainDbColumns>? db = null, BeaconChainSpec? spec = null) =>
        new(db ?? new MemColumnsDb<BeaconChainDbColumns>(), spec ?? FuluSpec);

    /// <summary>A store holding a minimal block at <paramref name="slot"/> under each of <paramref name="roots"/>, so gossip votes for them pass the seen-block rules.</summary>
    public static BeaconChainStore CreateStoreHoldingBlocks(BeaconChainSpec spec, ulong slot, params Hash256[] roots)
    {
        BeaconChainStore store = CreateBeaconChainStore(spec: spec);
        foreach (Hash256 root in roots)
        {
            store.PutForkedBlock(root, SignedBeaconBlockCodec.IsGloasSlot(slot, spec)
                ? new ForkedSignedBeaconBlock.OfGloas(CreateMinimalGloasBlock(slot))
                : new ForkedSignedBeaconBlock.OfFulu(TestChain.CreateBlock(slot, Hash256.Zero)));
        }

        return store;
    }

    public static PeerManager CreatePeerManager(BeaconP2P p2p, IBeaconChainConfig config, IBeaconChainStatusSource statusSource, ILogManager logManager,
        BeaconDiscovery? discovery = null, ITimestamper? timestamper = null, BeaconChainStore? store = null, BeaconChainSpec? spec = null)
    {
        timestamper ??= Timestamper.Default;
        spec ??= FuluSpec;
        store ??= CreateBeaconChainStore(spec: spec);
        return new(p2p, config, statusSource, logManager, discovery ?? CreateBeaconDiscovery(config, spec, store, timestamper, logManager), timestamper, store, spec);
    }

    public static BeaconDiscovery CreateBeaconDiscovery(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, IIPResolver ipResolver,
        ITimestamper timestamper, ILogManager logManager, INetworkStorage? peerStorage = null) =>
        new(config, spec, store, ipResolver, timestamper, logManager, peerStorage ?? new NetworkStorage(new MemDb(), logManager));

    private static BeaconDiscovery CreateBeaconDiscovery(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, ITimestamper timestamper,
        ILogManager logManager) =>
        CreateBeaconDiscovery(config, spec, store, Substitute.For<IIPResolver>(), timestamper, logManager);

    /// <summary>An unstarted host: it has no peer id and serves nothing until a test starts it.</summary>
    public static BeaconP2P CreateBeaconP2P(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, IBeaconChainStatusSource statusSource,
        ILogManager logManager, SlotClock clock, DataColumnSidecarPool? pool = null, IExecutionPayloadEnvelopePool? envelopePool = null) =>
        new(config, spec, store, statusSource, CreateLocalMetadataSource(config, store), pool ?? CreateDataColumnSidecarPool(config: config),
            envelopePool ?? CreateMemoryExecutionPayloadEnvelopePool(), logManager, clock, AdmitAllInboundPeers.Instance, NoGossipRouterConfigurer.Instance);

    public static GossipRouter CreateGossipRouter(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager, BeaconChainStore? store = null,
        IBeaconChainStatusSource? status = null, FailedBlockRoots? failedBlocks = null, IBlockHeaderGossipCheck? headers = null) =>
        new(spec, slotClock, logManager, store ?? CreateBeaconChainStore(spec: spec),
            status ?? new BeaconChainStatusHolder(spec, Timestamper.Default), failedBlocks ?? new(), headers ?? NoBlockHeaderCheck.Instance);

    public static ColumnGossipRouter CreateColumnGossipRouter(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager,
        DataColumnSidecarPool? pool = null, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        ForkChoiceSnapshotHolder? forkChoice = null, PubkeyCache? pubkeys = null, ProposerLookaheadHolder? proposerLookahead = null,
        FailedBlockRoots? failedBlocks = null) =>
        new(spec, slotClock, logManager, pool ?? CreateDataColumnSidecarPool(), store ?? CreateBeaconChainStore(spec: spec),
            status ?? new BeaconChainStatusHolder(spec, Timestamper.Default),
            forkChoice is null ? NoForkChoiceView.Instance : new SnapshotForkChoiceView(forkChoice),
            pubkeys is null ? UncheckedProposerSignatures.Instance : new PubkeyProposerSignatureCheck(spec, pubkeys),
            proposerLookahead is null ? NoExpectedProposerRule.Instance : new LookaheadExpectedProposerRule(proposerLookahead),
            failedBlocks ?? new());

    public static RangeSync CreateRangeSync(IBeaconSyncPeerPool peerPool, ILogManager logManager, DataColumnSidecarPool sidecarPool, BeaconChainSpec spec,
        SlotClock clock, INodeColumnCustodySource? custodySource = null) =>
        new(peerPool, logManager, sidecarPool, spec, clock, custodySource ?? new FixedCustodySource(null));

    public static BlockImporterFactory CreateBlockImporterFactory(BeaconChainSpec spec, BeaconChainStore store, PubkeyCache pubkeys, IEngineDriver engine,
        IBeaconChainConfig config, ILogManager logManager, DataColumnSidecarPool pool, SlotClock clock, CommitteeCacheLru committees,
        INodeColumnCustodySource? custody = null, ForkChoiceSnapshotHolder? forkChoiceSnapshots = null, ProposerLookaheadHolder? proposerLookaheads = null,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? columnRouter = null) =>
        new(spec, store, pubkeys, engine, config, logManager, pool, clock, committees, custody ?? new FixedCustodySource(null), forkChoiceSnapshots ?? new(),
            proposerLookaheads ?? new(), failedBlocks ?? new(), columnRouter ?? CreateColumnGossipRouter(spec, clock, logManager, pool, store));

    public static BeaconChainService CreateBeaconChainService(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, PubkeyCache pubkeyCache,
        CheckpointSync checkpointSync, BeaconSyncOrchestrator orchestrator, ExternalClDetector externalClDetector, ILogManager logManager,
        DataColumnSidecarPool? columnPool = null, ProcessStallWatchdog? watchdog = null, ColumnBackfill? columnBackfill = null)
    {
        columnPool ??= CreateDataColumnSidecarPool();
        return new(config, spec, store, pubkeyCache, checkpointSync, orchestrator, externalClDetector, logManager, columnPool,
            watchdog ?? new ProcessStallWatchdog(logManager), columnBackfill ?? CreateIdleColumnBackfill(store, columnPool, logManager));
    }

    /// <summary>A backfill with no custody to sample: run, it waits for one until cancelled.</summary>
    public static ColumnBackfill CreateIdleColumnBackfill(BeaconChainStore store, DataColumnSidecarPool pool, ILogManager logManager)
    {
        SlotClock clock = new(FuluSpec, Timestamper.Default);
        IBeaconSyncPeerPool peers = Substitute.For<IBeaconSyncPeerPool>();
        return new(store, pool, CreateRangeSync(peers, logManager, pool, FuluSpec, clock), peers, clock, FuluSpec, new BeaconChainStatusHolder(FuluSpec, Timestamper.Default),
            new FixedCustodySource(null), logManager);
    }

    public static BeaconSyncOrchestrator CreateBeaconSyncOrchestrator(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store,
        IBlockImporterFactory importerFactory, IEngineDriver engine, IBeaconSyncPeerPool peerPool, RangeSync rangeSync, SlotClock slotClock,
        GossipRouter gossipRouter, BeaconChainStatusHolder statusHolder, ILogManager logManager, BeaconP2P? p2p = null, PeerManager? peerManager = null,
        BeaconDiscovery? discovery = null, ColumnGossipRouter? columnRouter = null, DataColumnSidecarPool? columnPool = null,
        ExecutionPayloadEnvelopePool? envelopePool = null, HeadSnapshotHolder? headSnapshots = null, ColumnBackfill? columnBackfill = null,
        ForkChoiceSnapshotHolder? forkChoiceSnapshots = null)
    {
        columnPool ??= CreateDataColumnSidecarPool(config: config);
        envelopePool ??= CreateExecutionPayloadEnvelopePool(store);
        p2p ??= CreateBeaconP2P(config, spec, store, statusHolder, logManager, slotClock, columnPool, envelopePool);
        discovery ??= CreateBeaconDiscovery(config, spec, store, Timestamper.Default, logManager);
        return new(config, spec, store, importerFactory, engine, peerPool, rangeSync, slotClock, gossipRouter, statusHolder, logManager, p2p,
            peerManager ?? CreatePeerManager(p2p, config, statusHolder, logManager, discovery, store: store, spec: spec), discovery,
            columnRouter ?? CreateColumnGossipRouter(spec, slotClock, logManager, columnPool, store, statusHolder), columnPool, envelopePool, headSnapshots ?? new(),
            columnBackfill ?? CreateIdleColumnBackfill(store, columnPool, logManager), forkChoiceSnapshots ?? new());
    }

    public static BeaconBlocksByHeadProtocolV1 CreateBeaconBlocksByHeadProtocolV1(BeaconChainSpec spec, BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, store, clock ?? GenesisClock(spec));

    public static DataColumnSidecarsByRangeProtocol CreateDataColumnSidecarsByRangeProtocol(BeaconChainSpec spec, DataColumnSidecarPool pool,
        BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, pool, store, clock ?? FarFutureClock(spec));
}
