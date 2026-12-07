// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Crypto;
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
using Nethermind.BeaconChain.Sync;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using IIPResolver = Nethermind.Network.IIPResolver;
using INetworkStorage = Nethermind.Network.INetworkStorage;

namespace Nethermind.BeaconChain.Test;

/// <summary>Builds beacon services with only the dependencies a test cares about; the rest are left out.</summary>
internal static class BeaconTestServices
{
    public static DataColumnSidecarPool CreateDataColumnSidecarPool(int? capacity = null, BeaconChainStore? store = null, SlotClock? clock = null,
        IBeaconChainStatusSource? status = null, ILogManager? logManager = null, ColumnStoreWriter? storeWriter = null, IBeaconChainConfig? config = null)
    {
        config ??= new BeaconChainConfig();
        if (capacity is not null) config.DataColumnSidecarPoolCapacity = capacity.Value;
        return new(store, clock, status, logManager, storeWriter, config);
    }

    public static ExecutionPayloadEnvelopePool CreateExecutionPayloadEnvelopePool(int? capacity = null, BeaconChainStore? store = null,
        IBeaconChainStatusSource? status = null, ILogManager? logManager = null)
    {
        BeaconChainConfig config = new();
        if (capacity is not null) config.ExecutionPayloadEnvelopePoolCapacity = capacity.Value;
        return new(config, store, status, logManager);
    }

    public static LocalMetadataSource CreateLocalMetadataSource(IBeaconChainConfig? config = null, BeaconChainStore? store = null) =>
        new(config ?? new BeaconChainConfig(), store);

    public static CommitteeCacheLru CreateCommitteeCacheLru(int capacity = CommitteeCacheLru.DefaultCapacity) => new(capacity);

    public static BeaconChainStore CreateBeaconChainStore(IColumnsDb<BeaconChainDbColumns> db, BeaconChainSpec? spec = null) => new(db, spec);

    public static PeerManager CreatePeerManager(BeaconP2P p2p, IBeaconChainConfig config, IBeaconChainStatusSource statusSource, ILogManager logManager,
        BeaconDiscovery? discovery = null, ITimestamper? timestamper = null, BeaconChainStore? store = null, BeaconChainSpec? spec = null) =>
        new(p2p, config, statusSource, logManager, discovery, timestamper, store, spec);

    public static BeaconDiscovery CreateBeaconDiscovery(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, IIPResolver ipResolver,
        ITimestamper timestamper, ILogManager logManager, INetworkStorage? peerStorage = null) =>
        new(config, spec, store, ipResolver, timestamper, logManager, peerStorage);

    public static GossipRouter CreateGossipRouter(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager, BeaconChainStore? store = null,
        IBeaconChainStatusSource? status = null, FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null) =>
        new(spec, slotClock, logManager, store, status, failedBlocks, headers);

    public static ColumnGossipRouter CreateColumnGossipRouter(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager,
        DataColumnSidecarPool? pool = null, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        ForkChoiceSnapshotHolder? forkChoice = null, PubkeyCache? pubkeys = null, ProposerLookaheadHolder? proposerLookahead = null,
        FailedBlockRoots? failedBlocks = null) =>
        new(spec, slotClock, logManager, pool, store, status, forkChoice, pubkeys, proposerLookahead, failedBlocks);

    public static RangeSync CreateRangeSync(IBeaconSyncPeerPool peerPool, ILogManager logManager, DataColumnSidecarPool sidecarPool, BeaconChainSpec spec,
        SlotClock clock, BeaconDiscovery? discovery = null) =>
        new(peerPool, logManager, sidecarPool, spec, clock, discovery);

    public static BlockImporterFactory CreateBlockImporterFactory(BeaconChainSpec spec, BeaconChainStore store, PubkeyCache pubkeys, IEngineDriver engine,
        IBeaconChainConfig config, ILogManager logManager, DataColumnSidecarPool pool, SlotClock clock, CommitteeCacheLru committees,
        BeaconDiscovery? discovery = null, ForkChoiceSnapshotHolder? forkChoiceSnapshots = null, ProposerLookaheadHolder? proposerLookaheads = null,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? columnRouter = null) =>
        new(spec, store, pubkeys, engine, config, logManager, pool, clock, committees, discovery, forkChoiceSnapshots, proposerLookaheads, failedBlocks, columnRouter);

    public static BeaconChainService CreateBeaconChainService(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store, PubkeyCache pubkeyCache,
        CheckpointSync checkpointSync, BeaconSyncOrchestrator orchestrator, ExternalClDetector externalClDetector, ILogManager logManager,
        DataColumnSidecarPool? columnPool = null, ProcessStallWatchdog? watchdog = null, ColumnBackfill? columnBackfill = null) =>
        new(config, spec, store, pubkeyCache, checkpointSync, orchestrator, externalClDetector, logManager, columnPool, watchdog, columnBackfill);

    public static BeaconSyncOrchestrator CreateBeaconSyncOrchestrator(IBeaconChainConfig config, BeaconChainSpec spec, BeaconChainStore store,
        IBlockImporterFactory importerFactory, IEngineDriver engine, IBeaconSyncPeerPool peerPool, RangeSync rangeSync, SlotClock slotClock,
        GossipRouter gossipRouter, BeaconChainStatusHolder statusHolder, ILogManager logManager, BeaconP2P? p2p = null, PeerManager? peerManager = null,
        BeaconDiscovery? discovery = null, ColumnGossipRouter? columnRouter = null, DataColumnSidecarPool? columnPool = null,
        ExecutionPayloadEnvelopePool? envelopePool = null, HeadSnapshotHolder? headSnapshots = null, ColumnBackfill? columnBackfill = null,
        ForkChoiceSnapshotHolder? forkChoiceSnapshots = null) =>
        new(config, spec, store, importerFactory, engine, peerPool, rangeSync, slotClock, gossipRouter, statusHolder, logManager, p2p, peerManager,
            discovery, columnRouter, columnPool, envelopePool, headSnapshots, columnBackfill, forkChoiceSnapshots);

    public static BeaconBlocksByHeadProtocolV1 CreateBeaconBlocksByHeadProtocolV1(BeaconChainSpec spec, BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, store, clock);

    public static DataColumnSidecarsByRangeProtocol CreateDataColumnSidecarsByRangeProtocol(BeaconChainSpec spec, DataColumnSidecarPool pool,
        BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, pool, store, clock);
}
