// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Logging;
using NSubstitute;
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

    public static BeaconBlocksByHeadProtocolV1 CreateBeaconBlocksByHeadProtocolV1(BeaconChainSpec spec, BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, store, clock ?? GenesisClock(spec));

    public static DataColumnSidecarsByRangeProtocol CreateDataColumnSidecarsByRangeProtocol(BeaconChainSpec spec, DataColumnSidecarPool pool,
        BeaconChainStore store, SlotClock? clock = null) =>
        new(spec, pool, store, clock ?? FarFutureClock(spec));
}
