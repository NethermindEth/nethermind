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

    /// <summary>A block handler over an empty store that queues to <paramref name="queue"/>, by default one that takes every block.</summary>
    public static BeaconBlockGossipHandler CreateBlockGossipHandler(BeaconChainSpec spec, SlotClock clock, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        ColumnGossipRouter? headers = null, ILogManager? logManager = null, Lazy<IGossipBeaconBlockQueue>? queue = null)
    {
        logManager ??= LimboLogs.Instance;
        return new(spec, clock, logManager, store ?? CreateBeaconChainStore(spec: spec), status ?? new BeaconChainStatusHolder(spec, Timestamper.Default),
            headers ?? new ColumnGossipRouter(spec, clock, logManager), queue ?? new Lazy<IGossipBeaconBlockQueue>(new TestBlockQueue()));
    }

    /// <summary>A router over an empty store whose default <paramref name="headers"/> has no fork-choice snapshot, so no block header verifies.</summary>
    public static GossipRouter CreateGossipRouter(BeaconChainSpec spec, SlotClock clock, BeaconChainStore? store = null, IBeaconChainStatusSource? status = null,
        FailedBlockRoots? failedBlocks = null, ColumnGossipRouter? headers = null, ILogManager? logManager = null, Func<string, ITopic>? getTopic = null,
        IGossipBeaconBlockQueue? blockQueue = null, BeaconBlockGossipHandler? blocks = null)
    {
        logManager ??= LimboLogs.Instance;
        failedBlocks ??= new FailedBlockRoots();
        store ??= CreateBeaconChainStore(spec: spec);
        status ??= new BeaconChainStatusHolder(spec, Timestamper.Default);
        headers ??= new ColumnGossipRouter(spec, clock, logManager);
        return new(spec, clock, logManager, store, status, failedBlocks, headers,
            blocks ?? CreateBlockGossipHandler(spec, clock, store, status, headers, logManager, new Lazy<IGossipBeaconBlockQueue>(blockQueue ?? new TestBlockQueue())),
            new SingleAttestationValidator(spec, clock, new HeadSnapshotHolder(), new PubkeyCache(), new CommitteeCacheLru(), failedBlocks, new AttestationPool(clock)),
            new Lazy<IBeaconP2P>(new StubBeaconP2P(getTopic ?? (static _ => new GossipDigestWindowTests.SilentTopic()))));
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
        ISeenProposals seenProposals,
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
        return new(config, spec, store, importerFactory, engine, peerManager, rangeSync, slotClock, gossipRouter, seenProposals, statusHolder, logManager,
            p2p ?? Substitute.For<IBeaconP2P>(),
            discovery,
            columnRouter ?? new ColumnGossipRouter(spec, slotClock, logManager),
            columnPool,
            envelopePool ?? CreateExecutionPayloadEnvelopePool(store),
            headSnapshots,
            columnBackfill ?? new ColumnBackfill(store, columnPool, rangeSync, peerManager, slotClock, spec, statusHolder, new DiscoveryNodeCustodySource(discovery), logManager),
            new ForkChoiceSnapshotHolder(),
            new AttestationSubnets(spec, gossipRouter, new LocalMetadataSource(), discovery, headSnapshots, new CommitteeCacheLru(), logManager));
    }
}

/// <summary>Records the blocks queued for import, in place of the sync orchestrator.</summary>
/// <param name="onBlock">Runs for each block taken.</param>
/// <param name="refusals">How many of the first blocks are refused, as by a full queue.</param>
internal sealed class TestBlockQueue(Action<ForkedSignedBeaconBlock, GossipVerdict>? onBlock = null, int refusals = 0) : IGossipBeaconBlockQueue
{
    /// <summary>The blocks offered, the refused ones included.</summary>
    public List<(ForkedSignedBeaconBlock Block, GossipVerdict Verdict)> Offered { get; } = [];

    public bool TryQueueBlock(ForkedSignedBeaconBlock block, GossipVerdict verdict)
    {
        Offered.Add((block, verdict));
        if (Offered.Count <= refusals) return false;
        onBlock?.Invoke(block, verdict);
        return true;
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
