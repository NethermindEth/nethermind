// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.BeaconChain;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.ReqResp;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.LightClient.Consensus;
using Nethermind.Libp2p.Core;
using Nethermind.Logging;
using NSubstitute;
using Nethermind.BeaconChain.P2P.Gossip;

namespace Nethermind.LightClient.Test;

public class BeaconPeerTransportTests
{
    [Test]
    public async Task Peer_loop_failures_are_logged_before_transport_shutdown()
    {
        InterfaceLogger sink = Substitute.For<InterfaceLogger>();
        sink.IsError.Returns(true);
        Nethermind.Logging.ILogger logger = new(sink);
        ILogManager logs = Substitute.For<ILogManager>();
        logs.GetClassLogger<BeaconPeerTransport>().Returns(logger);
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, logs, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), quicPort: 0);
        TaskCompletionSource loop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MethodInfo observe = typeof(BeaconPeerTransport).GetMethod("ObservePeerLoopAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task observed = (Task)observe.Invoke(transport, ["test", loop.Task])!;
        IOException failure = new("Injected peer worker failure.");
        loop.SetException(failure);
        await observed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Assert.That(observed.Exception!.InnerException, Is.SameAs(failure));
        sink.Received().Error("Beacon test stopped unexpectedly.", failure);
    }

    [Test]
    public async Task Only_the_light_client_host_registers_light_client_request_protocols([Values] bool lightClient)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStatusHolder status = new(ConsensusTests.Spec, Timestamper.Default);
        await using BeaconP2P host = new(new BeaconChainConfig { LightClientRequests = lightClient }, ConsensusTests.Spec, new BeaconChainStore(db, ConsensusTests.Spec), status,
            new LocalMetadataSource(new BeaconChainConfig(), new BeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>(), ConsensusTests.Spec)),
            new DataColumnSidecarPool(store: null, clock: null, status: null, logManager: null, storeWriter: null, new BeaconChainConfig()),
            new ExecutionPayloadEnvelopePool(new BeaconChainConfig(), store: null, status: null, logManager: null), LimboLogs.Instance,
            messageValidator: null, new SlotClock(ConsensusTests.Spec, Timestamper.Default), peerPool: null, NoGossipRouterConfigurer.Instance);
        IServiceProvider services = (IServiceProvider)typeof(BeaconP2P).GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
        services.GetRequiredService<IPeerFactory>();
        IProtocolStackSettings stack = services.GetRequiredService<IProtocolStackSettings>();
        string[] protocols = stack.Protocols!.Keys.Concat(stack.Protocols.Values.SelectMany(static choices => choices))
            .Select(static value => value.Protocol.Id).ToArray();
        string[] ids = [new LightClientBootstrapProtocol(ConsensusTests.Spec).Id, new LightClientUpdatesByRangeProtocol(ConsensusTests.Spec).Id,
            new LightClientFinalityUpdateProtocol(ConsensusTests.Spec).Id, new LightClientOptimisticUpdateProtocol(ConsensusTests.Spec).Id];
        foreach (string id in ids)
            Assert.That(protocols.Contains(id), Is.EqualTo(lightClient), id);
    }

    [TestCase(-1, false)]
    [TestCase(65536, false)]
    [TestCase(9060, false)]
    [TestCase(0, true)]
    [TestCase(65535, true)]
    public async Task Quic_ports_are_validated_before_network_startup(int quicPort, bool valid)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStatusHolder status = new(ConsensusTests.Spec, Timestamper.Default);
        BeaconP2P Create() => new(new BeaconChainConfig { QuicPort = quicPort }, ConsensusTests.Spec, new BeaconChainStore(db, ConsensusTests.Spec), status,
            new LocalMetadataSource(new BeaconChainConfig(), new BeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>(), ConsensusTests.Spec)),
            new DataColumnSidecarPool(store: null, clock: null, status: null, logManager: null, storeWriter: null, new BeaconChainConfig()),
            new ExecutionPayloadEnvelopePool(new BeaconChainConfig(), store: null, status: null, logManager: null), LimboLogs.Instance,
            messageValidator: null, new SlotClock(ConsensusTests.Spec, Timestamper.Default), peerPool: null, NoGossipRouterConfigurer.Instance);
        if (valid)
        {
            await using BeaconP2P host = Create();
        }
        else Assert.That(Create, Throws.InstanceOf<ArgumentException>());
    }

    public enum LightClientWireFailure { None, WrongContext, ExtraChunk, Empty }

    [Test]
    [CancelAfter(10_000)]
    public async Task Light_client_protocols_validate_fork_context_and_response_count([Range(0, 3)] int kind,
        [Values] LightClientWireFailure failure, CancellationToken token)
    {
        Nethermind.Libp2p.Core.Channel channel = new();
        IChannel remote = channel.Reverse;
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1);
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        byte[] payload = kind switch
        {
            0 => LightClientWireCodec.EncodeBootstrap(bootstrap, ConsensusTests.Spec),
            1 => LightClientWireCodec.EncodeUpdate(update, ConsensusTests.Spec),
            2 => LightClientWireCodec.EncodeFinality(new()
            {
                AttestedHeader = update.AttestedHeader,
                FinalizedHeader = update.FinalizedHeader,
                FinalityBranch = update.FinalityBranch,
                SyncAggregate = update.SyncAggregate,
                SignatureSlot = update.SignatureSlot,
            }, ConsensusTests.Spec),
            _ => LightClientWireCodec.EncodeOptimistic(new()
            {
                AttestedHeader = update.AttestedHeader,
                SyncAggregate = update.SyncAggregate,
                SignatureSlot = update.SignatureSlot,
            }, ConsensusTests.Spec),
        };
        Task serving = ServeAsync();
        Task response = DialAsync();
        try
        {
            if (failure == LightClientWireFailure.None) await response;
            else
            {
                byte code = failure == LightClientWireFailure.Empty && kind == 1
                    ? ReqRespFraming.ResponseCode.ResourceUnavailable : ReqRespFraming.ResponseCode.InvalidRequest;
                Assert.That(async () => await response, Throws.TypeOf<Eth2ReqRespException>().With.Property(nameof(Eth2ReqRespException.ResponseCode)).EqualTo(code));
            }
        }
        finally
        {
            await channel.AbortAsync();
            await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await response.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task ServeAsync()
        {
            using ChannelStream stream = new(remote, leaveOpen: true);
            if (kind < 2)
            {
                byte[] request = await ReqRespFraming.ReadRequestAsync(stream, kind == 0 ? 32 : 16, token);
                Assert.That(request, Has.Length.EqualTo(kind == 0 ? 32 : 16));
            }
            else Assert.That(await stream.ReadAsync(new byte[1], token), Is.Zero);
            if (failure != LightClientWireFailure.Empty)
            {
                byte[] context = ForkDigest.Compute(ConsensusTests.Spec, 0);
                if (failure == LightClientWireFailure.WrongContext) context[0] ^= 1;
                await ReqRespFraming.WriteResponseChunkAsync(stream, ReqRespFraming.ResponseCode.Success, context, payload, token);
                if (failure == LightClientWireFailure.ExtraChunk)
                    await ReqRespFraming.WriteResponseChunkAsync(stream, ReqRespFraming.ResponseCode.Success, context, payload, token);
            }
            await remote.WriteEofAsync(token).OrThrow();
        }

        async Task DialAsync()
        {
            ISessionContext context = Substitute.For<ISessionContext>();
            switch (kind)
            {
                case 0: await new LightClientBootstrapProtocol(ConsensusTests.Spec).DialAsync(channel, context, Hash256.Zero); break;
                case 1: await new LightClientUpdatesByRangeProtocol(ConsensusTests.Spec).DialAsync(channel, context, new(0)); break;
                case 2: await new LightClientFinalityUpdateProtocol(ConsensusTests.Spec).DialAsync(channel, context, new(0)); break;
                default: await new LightClientOptimisticUpdateProtocol(ConsensusTests.Spec).DialAsync(channel, context, new(0)); break;
            }
        }
    }

    [Test]
    public async Task Committee_catch_up_tries_a_learning_supplier_after_a_faster_valid_non_learning_update()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(8190, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 8190);
        store.Process(ConsensusTests.Update(8190, 8190, 8191, 1, nextKey: 2), 8202);
        store.Process(ConsensusTests.Update(8192, 8193, 8194, 2), 8202);
        BootstrapPeer fast = new(bootstrap, "non-learning");
        BootstrapPeer honest = new(bootstrap, "learning");
        ManualDeadlineClock clock = new();
        clock.SetSlot(8202);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(fast, PeerDirection.Outbound);
        providers.Admit(honest, PeerDirection.Outbound);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers, concurrency: 3);
        LightClientUpdate nonLearning = ConsensusTests.Update(8191, 8200, 8201, 2, nextKey: 3);
        LightClientUpdate learning = ConsensusTests.Update(8192, 8200, 8201, 2, nextKey: 3);
        List<IBeaconSyncPeer> attempted = [];

        await ConsensusSync.CatchUpAsync(store, ConsensusTests.Spec, async (period, validate, token) =>
        {
            Assert.That(period, Is.EqualTo(1));
            (LightClientUpdate? response, _) = await requests.RequestAsync<LightClientUpdate>([fast, honest],
                (peer, _) =>
                {
                    attempted.Add(peer);
                    return Task.FromResult(ReferenceEquals(peer, fast) ? nonLearning : learning);
                }, async (value, validationToken) => { await validate(value, validationToken); return true; }, token);
            return response!;
        }, () => 8202, (value, _) => { store.Process(value, 8202); return Task.CompletedTask; }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NextSyncCommitteeKnown, Is.True);
            Assert.That(attempted, Is.EqualTo(new[] { fast, honest }));
            Assert.That(providers.Preferred<LightClientUpdate>([fast, honest], 0), Is.EqualTo(1));
            Assert.That(fast.Failures, Is.Empty);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task A_nonlearning_update_round_returns_to_forced_committee_recovery(CancellationToken token)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(8190, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 8190);
        store.Process(ConsensusTests.Update(8190, 8190, 8191, 1, nextKey: 2), 8191);
        LightClientUpdate signed = ConsensusTests.Update(0, 8192, 8193, 2);
        store.Process(new LightClientOptimisticUpdate
        {
            AttestedHeader = signed.AttestedHeader,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        }, 8193);
        LightClientUpdate nonlearning = ConsensusTests.Update(8191, 8192, 8193, 2, participants: 1);
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession first = fixture.Add(), second = fixture.Add();
        foreach (BootstrapSession peer in new[] { first, second })
            peer.Session.DialAsync<LightClientUpdatesByRangeProtocol, Uint64Request, LightClientUpdate>(Arg.Any<Uint64Request>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(nonlearning));

        await ConsensusSync.CatchUpAsync(store, ConsensusTests.Spec, fixture.UpdateAsync, () => 16384,
            (update, _) => { store.Process(update, 16384); return Task.CompletedTask; }, token).WaitAsync(TimeSpan.FromSeconds(2), token);
        LightClientUpdate? forced = store.ForceUpdateRecent(16384);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forced, Is.Not.Null);
            Assert.That(store.Period, Is.EqualTo(1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8190));
            Assert.That(BootstrapAbsenceFixture.Failures(first.Peer), Is.Zero);
            Assert.That(BootstrapAbsenceFixture.Failures(second.Peer), Is.Zero);
        }
    }

    [Test]
    public async Task Successful_poll_rounds_are_debug_only([Values] bool advances)
    {
        InterfaceLogger sink = Substitute.For<InterfaceLogger>();
        sink.IsInfo.Returns(true);
        sink.IsDebug.Returns(true);
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1));
        BeaconPeerTransport.PeerRequests requests = new(logger: new Nethermind.Logging.ILogger(sink));
        for (int i = 0; i < 3; i++)
            await requests.RequestAsync([peer], static (value, _) => Task.FromResult(value.Id),
                (_, _) => Task.FromResult(advances), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sink.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(InterfaceLogger.Info)), Is.Zero);
            Assert.That(sink.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(InterfaceLogger.Debug)
                && call.GetArguments()[0] is string message && message.Contains(" round:")), Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Poll_rounds_without_valid_data_remain_visible([Values] bool unavailable)
    {
        InterfaceLogger sink = Substitute.For<InterfaceLogger>();
        sink.IsInfo.Returns(true);
        sink.IsDebug.Returns(true);
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1));
        Exception failure = unavailable ? BootstrapUnavailable() : new EndOfStreamException("Request failed.");
        BeaconPeerTransport.PeerRequests requests = new(logger: new Nethermind.Logging.ILogger(sink));

        await requests.RequestAsync<string>([peer], (_, _) => Task.FromException<string>(failure),
            static (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.That(sink.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(InterfaceLogger.Info)
            && call.GetArguments()[0] is string message && message.Contains(" round:")), Is.EqualTo(1));
    }

    [Test]
    public async Task An_empty_update_range_preserves_the_validated_protocol_preference([Values] bool wrapped)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1));
        providers.Admit(peer, PeerDirection.Outbound);
        providers.RecordValidated(peer, ConsensusTests.Update(1, 13, 14, 1, nextKey: 2));
        Exception unavailable = new Eth2ReqRespException("No update in the requested period", ReqRespFraming.ResponseCode.ResourceUnavailable);
        if (wrapped) unavailable = new AggregateException(unavailable);

        await new BeaconPeerTransport.PeerRequests(providers: providers).RequestAsync<LightClientUpdate>([peer],
            (_, _) => Task.FromException<LightClientUpdate>(unavailable), static (_, _) => Task.FromResult(true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(providers.Preferred<LightClientUpdate>([peer], 0), Is.Zero);
            Assert.That(providers.CanRequest<LightClientUpdate>(peer), Is.True);
            Assert.That(peer.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task An_unsigned_future_update_from_a_known_committee_is_a_protocol_violation()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        BootstrapPeer peer = new(bootstrap);
        LightClientUpdate update = ConsensusTests.Update(1, 2, 12, 1);
        update.SyncAggregate!.SyncCommitteeSignature = default;

        await new BeaconPeerTransport.PeerRequests().RequestAsync([peer], (_, _) => Task.FromResult(update),
            Validate<LightClientUpdate>(value => store.Process(value, 11)), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Failures, Is.EqualTo(new[] { PeerFailureReason.ProtocolViolation }));
            Assert.That(store.CurrentMaxParticipants, Is.Zero);
        }
    }

    [Test]
    public async Task Repeated_updates_from_an_unknown_committee_are_penalized()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        BootstrapPeer peer = new(bootstrap);
        LightClientUpdate update = ConsensusTests.Update(1, 2, 8193, 1);
        update.SyncAggregate!.SyncCommitteeSignature = default;
        BeaconPeerTransport.PeerRequests requests = new();

        for (int i = 0; i < 2; i++)
            await requests.RequestAsync([peer], (_, _) => Task.FromResult(update), Validate<LightClientUpdate>(value => store.Process(value, 8192)), CancellationToken.None);
        Assert.That(peer.Failures, Is.Empty);
        await requests.RequestAsync([peer], (_, _) => Task.FromResult(update), Validate<LightClientUpdate>(value => store.Process(value, 8192)), CancellationToken.None);
        Assert.That(peer.Failures, Is.EqualTo(new[] { PeerFailureReason.RequestFailed }));
    }

    [Test]
    public async Task Local_clock_and_authenticated_future_updates_do_not_penalize_honest_peers([Values] bool beforeValidation)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        if (beforeValidation) store.Process(ConsensusTests.Update(1, 10, 11, 1), 11);
        ManualDeadlineClock clock = new();
        clock.SetSlot(11);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);
        BootstrapPeer[] peers = ProviderPeers(3);
        LightClientUpdate update = ConsensusTests.Update(1, 10, 12, 1);
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);

        foreach (BootstrapPeer peer in peers)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Task Request() => requests.RequestAsync([peer], (_, _) => Task.FromResult(update),
                    Validate<LightClientUpdate>(value =>
                    {
                        store.RequireRecent(beforeValidation ? 9UL : 11UL);
                        store.Process(value, 11);
                    }), CancellationToken.None);
                if (beforeValidation)
                    Assert.That(async () => await Request(), Throws.TypeOf<LightClientClockException>());
                else
                    await Request();
            }
        }

        using (Assert.EnterMultipleScope())
        {
            foreach (BootstrapPeer peer in peers)
            {
                Assert.That(peer.Failures, Is.Empty);
                Assert.That(providers.CanRequest<LightClientUpdate>(peer), Is.True);
            }
        }
    }

    [Test]
    public async Task Replayed_valid_signatures_with_future_slot_metadata_do_not_block_other_suppliers(
        [Values(12UL, 31UL)] ulong signatureSlot)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        BootstrapPeer[] peers = ProviderPeers(2);
        LightClientUpdate replayed = ConsensusTests.Update(2, 3, 4, 1);
        replayed.SignatureSlot = signatureSlot;
        LightClientUpdate current = ConsensusTests.Update(2, 10, 11, 1);
        List<IBeaconSyncPeer> attempted = [];

        (LightClientUpdate? accepted, _) = await new BeaconPeerTransport.PeerRequests().RequestAsync(peers, (peer, _) =>
        {
            attempted.Add(peer);
            return Task.FromResult(ReferenceEquals(peer, peers[0]) ? replayed : current);
        }, Validate<LightClientUpdate>(value => store.Process(value, 11)), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.SameAs(current));
            Assert.That(attempted, Is.EqualTo(peers));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10));
            Assert.That(peers[0].Failures, Is.Empty);
            Assert.That(peers[1].Failures, Is.Empty);
        }
    }

    [Test]
    public async Task A_local_clock_failure_cancels_and_joins_other_inflight_suppliers()
    {
        BootstrapPeer[] peers = ProviderPeers(2);
        TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(string? Response, bool SawInapplicable)> round = new BeaconPeerTransport.PeerRequests(concurrency: 2)
            .RequestAsync(peers, async (peer, token) =>
            {
                if (ReferenceEquals(peer, peers[0])) return await response.Task;
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { joined.SetResult(); }
                return peer.Id;
            }, static (_, _) => throw new LightClientClockException(), CancellationToken.None);
        response.SetResult(peers[0].Id);

        Assert.That(async () => await round, Throws.TypeOf<LightClientClockException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(joined.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(peers[0].Failures, Is.Empty);
            Assert.That(peers[1].Failures, Is.Empty);
        }
    }

    [TestCase(11UL, 8193UL)]
    [TestCase(4000UL, 8192UL)]
    [TestCase(4000UL, 8193UL)]
    [TestCase(8191UL, 8193UL)]
    [TestCase(11UL, 1_000_000UL)]
    public async Task An_unsigned_update_from_an_implausible_future_period_is_a_protocol_violation(ulong currentSlot, ulong signatureSlot)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        BootstrapPeer peer = new(bootstrap);
        LightClientUpdate update = ConsensusTests.Update(1, 2, signatureSlot, 1);
        update.SyncAggregate!.SyncCommitteeSignature = default;

        await new BeaconPeerTransport.PeerRequests().RequestAsync([peer], (_, _) => Task.FromResult(update),
            Validate<LightClientUpdate>(value => store.Process(value, currentSlot)), CancellationToken.None);

        Assert.That(peer.Failures, Is.EqualTo(new[] { PeerFailureReason.ProtocolViolation }));
    }

    [Test]
    public async Task A_valid_response_resets_consecutive_local_rejections()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        BootstrapPeer peer = new(bootstrap);
        BeaconPeerTransport.PeerRequests requests = new();
        LightClientUpdate future = ConsensusTests.Update(1, 2, 8193, 1);
        Task Request(LightClientUpdate update) => requests.RequestAsync([peer], (_, _) => Task.FromResult(update),
            Validate<LightClientUpdate>(value => store.Process(value, 8192)), CancellationToken.None);
        await Request(future);
        await Request(future);
        await Request(ConsensusTests.Update(1, 3, 4, 1));
        await Request(future);
        await Request(future);
        Assert.That(peer.Failures, Is.Empty);
        await Request(future);
        Assert.That(peer.Failures, Is.EqualTo(new[] { PeerFailureReason.RequestFailed }));
    }

    [TestCase(true, "gossip")]
    [TestCase(true, "update")]
    [TestCase(true, "finality")]
    [TestCase(false, "gossip")]
    [TestCase(false, "update")]
    [TestCase(false, "optimistic")]
    public void Freshness_on_another_protocol_does_not_suppress_supplier_search(bool needsOptimistic, string credit)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(16);
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(14);
        LightClientUpdate signed = ConsensusTests.Update(1, 13, 14, 1, nextKey: 2);
        foreach (BootstrapPeer peer in peers.Take(4))
        {
            if (credit == "gossip") providers.RecordGossip(new PeerId(BeaconPeerTransport.PeerProviders.Identity(peer.Id)), 13);
            else if (credit == "update") providers.RecordValidated(peer, signed);
            else if (credit == "optimistic") providers.RecordValidated(peer, Optimistic(13));
            else providers.RecordValidated(peer, new LightClientFinalityUpdate
            {
                AttestedHeader = signed.AttestedHeader,
                FinalizedHeader = signed.FinalizedHeader,
                FinalityBranch = signed.FinalityBranch,
                SyncAggregate = signed.SyncAggregate,
                SignatureSlot = signed.SignatureSlot,
            });
        }
        if (needsOptimistic) providers.Failed<LightClientOptimisticUpdate>(peers[^1]);
        else providers.Failed<LightClientFinalityUpdate>(peers[^1]);

        Assert.That(providers.Maintain(Connected(peers)).Recycle, Is.SameAs(peers[^1]));
    }

    [Test]
    public void Unavailable_peers_are_not_recycled_below_the_connection_target([Values(4, 8, 15)] int connected)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(connected);
        foreach (BootstrapPeer peer in peers)
        {
            providers.Admit(peer, PeerDirection.Outbound);
            providers.Failed<LightClientOptimisticUpdate>(peer);
            providers.Failed<LightClientFinalityUpdate>(peer);
        }
        clock.SetSlot(14);
        for (int tick = 0; tick < 4; tick++)
        {
            Assert.That(providers.Maintain(Connected(peers)).Recycle, Is.Null);
            clock.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public void First_gossip_deliverer_is_retained_while_its_update_is_fresh([Values(10UL, 11UL)] ulong gossipLag)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = Enumerable.Range(0, 16).Select(static _ => HintPeer()).ToArray();
        foreach (BootstrapPeer peer in peers.Take(3)) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(14);
        foreach (BootstrapPeer peer in peers.Skip(3)) providers.Admit(peer, PeerDirection.Outbound);
        foreach (BootstrapPeer peer in peers.Take(2))
        {
            providers.RecordValidated(peer, Optimistic(13));
            LightClientUpdate signed = ConsensusTests.Update(1, 13, 14, 1);
            providers.RecordValidated(peer, new LightClientFinalityUpdate
            {
                AttestedHeader = signed.AttestedHeader,
                FinalizedHeader = signed.FinalizedHeader,
                FinalityBranch = signed.FinalityBranch,
                SyncAggregate = signed.SyncAggregate,
                SignatureSlot = signed.SignatureSlot,
            });
        }
        providers.RecordGossip(new PeerId(BeaconPeerTransport.PeerProviders.Identity(peers[2].Id)), 14 - gossipLag);

        Assert.That(providers.Maintain(Connected(peers)).Recycle, gossipLag == 10 ? Is.Null : Is.SameAs(peers[2]));
    }

    [Test]
    public void A_new_unavailable_supplier_keeps_its_admission_grace([Values(29, 30)] int seconds)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(16);
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);
        providers.Failed<LightClientOptimisticUpdate>(peers[^1]);
        clock.Advance(TimeSpan.FromSeconds(seconds));

        Assert.That(providers.Maintain(Connected(peers)).Recycle, seconds < 30 ? Is.Null : Is.SameAs(peers[^1]));
    }

    [Test]
    public void Gossip_suppliers_do_not_stop_the_search_for_a_needed_committee_supplier([Values(3, 4)] int gossipSuppliers,
        [Values(8, 16)] int connectedCount)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(connectedCount);
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(14);
        for (int i = 0; i < gossipSuppliers; i++) providers.RecordGossip(new PeerId(BeaconPeerTransport.PeerProviders.Identity(peers[i].Id)), 13);
        providers.Failed<LightClientUpdate>(peers[^1]);

        (IBeaconSyncPeer? recycle, _) = providers.Maintain(Connected(peers), needsCommitteeSupplier: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recycle, connectedCount < 16 ? Is.Null : Is.SameAs(peers[^1]));
            Assert.That(providers.FanOut<LightClientUpdate>(3), Is.EqualTo(6));
        }
        providers.RecordValidated(peers[^1], ConsensusTests.Update(1, 13, 14, 1, nextKey: 2));
        Assert.That(providers.FanOut<LightClientUpdate>(3), Is.EqualTo(3));
    }

    [Test]
    public async Task Beacon_status_starts_without_claiming_verified_or_servable_data()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(120);
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), time: clock, quicPort: 0);
        IBeaconChainStatusSource source = StatusSource(transport);

        StatusMessageV2 status = source.CurrentStatus;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        BeaconP2P host = (BeaconP2P)typeof(BeaconPeerTransport).GetField("_p2p", flags)!.GetValue(transport)!;
        LocalMetadataSource metadata = (LocalMetadataSource)typeof(BeaconP2P).GetField("_metadataSource", flags)!.GetValue(host)!;

        BeaconDiscovery discovery = (BeaconDiscovery)typeof(BeaconPeerTransport).GetField("_discovery", flags)!.GetValue(transport)!;
        typeof(BeaconDiscovery).GetMethod("CreateDiscv5Services", flags)!.Invoke(discovery, [System.Net.IPAddress.Loopback]);
        Nethermind.Network.Enr.NodeRecord wire = Nethermind.Network.Enr.NodeRecord.FromEnrString(discovery.LocalNodeRecord.ToString());
        object[] custody = [wire, 1UL];
        bool decodedCustody = (bool)typeof(BeaconDiscovery).GetMethod("TryGetCustodyGroupCount", flags | BindingFlags.Static)!.Invoke(null, custody)!;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(status.HeadRoot, Is.EqualTo(Hash256.Zero));
        Assert.That(status.HeadSlot, Is.Zero);
        Assert.That(status.FinalizedRoot, Is.EqualTo(Hash256.Zero));
        Assert.That(status.FinalizedEpoch, Is.Zero);
        Assert.That(status.EarliestAvailableSlot, Is.EqualTo(121));
        Assert.That(source.ExecutionInSync, Is.False);
        Assert.That(source.CurrentHead.FullHeadRoot, Is.Null);
        Assert.That(metadata.Current.CustodyGroupCount, Is.Zero);
        Assert.That(decodedCustody, Is.True);
        Assert.That(custody[1], Is.EqualTo(0UL));
    }

    [TestCase(0UL, 0UL, true)]
    [TestCase(31UL, 1UL, false)]
    [TestCase(32UL, 1UL, false)]
    [TestCase(32UL, 1UL, true)]
    [TestCase(33UL, 2UL, false)]
    [TestCase(33UL, 0UL, true)]
    [TestCase(63UL, 2UL, false)]
    [TestCase(64UL, 2UL, false)]
    public async Task Beacon_status_advertises_conservative_verified_checkpoints(ulong finalizedSlot, ulong expectedEpoch, bool bootstrap)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(120);
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), time: clock, quicPort: 0);
        LightClientHeader finalized = ConsensusTests.Bootstrap(finalizedSlot, 1).Header!;
        LightClientHeader optimistic = ConsensusTests.Bootstrap(finalizedSlot + 32, 1).Header!;

        Hash256 bootstrapRoot = SszRoots.HashTreeRoot((bootstrap ? finalized : ConsensusTests.Bootstrap(1, 1).Header!).Beacon!);
        transport.PublishVerifiedHeads(finalized, optimistic, bootstrapRoot);

        IBeaconChainStatusSource source = StatusSource(transport);
        (StatusMessageV2 status, Hash256? fullHeadRoot) = source.CurrentHead;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(status.HeadRoot, Is.EqualTo(SszRoots.HashTreeRoot(optimistic.Beacon!)));
        Assert.That(status.HeadSlot, Is.EqualTo(optimistic.Beacon!.Slot));
        Assert.That(status.FinalizedRoot, Is.EqualTo(expectedEpoch == 0 ? Hash256.Zero : SszRoots.HashTreeRoot(finalized.Beacon!)));
        Assert.That(status.FinalizedEpoch, Is.EqualTo(expectedEpoch));
        Assert.That(status.EarliestAvailableSlot, Is.EqualTo(121));
        Assert.That(source.JustifiedRoot, Is.EqualTo(Hash256.Zero));
        Assert.That(source.ExecutionInSync, Is.False);
        Assert.That(fullHeadRoot, Is.Null);
    }

    [Test]
    public async Task Beacon_status_publication_copies_headers_and_replaces_the_snapshot_atomically()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(120);
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), time: clock, quicPort: 0);
        LightClientHeader finalized = ConsensusTests.Bootstrap(31, 1).Header!;
        LightClientHeader optimistic = ConsensusTests.Bootstrap(63, 1).Header!;
        Hash256 finalizedRoot = SszRoots.HashTreeRoot(finalized.Beacon!);
        Hash256 headRoot = SszRoots.HashTreeRoot(optimistic.Beacon!);
        Hash256 bootstrapRoot = SszRoots.HashTreeRoot(ConsensusTests.Bootstrap(1, 1).Header!.Beacon!);
        transport.PublishVerifiedHeads(finalized, optimistic, bootstrapRoot);
        IBeaconChainStatusSource source = StatusSource(transport);
        (StatusMessageV2 held, Hash256? fullHeadRoot) = source.CurrentHead;
        finalized.Beacon!.Slot = 100;
        finalized.Beacon.StateRoot = Hash256.Zero;
        optimistic.Beacon!.Slot = 101;
        optimistic.Beacon.StateRoot = Hash256.Zero;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.CurrentStatus.HeadRoot, Is.EqualTo(headRoot));
            Assert.That(source.CurrentStatus.FinalizedRoot, Is.EqualTo(finalizedRoot));
        }
        LightClientHeader nextFinalized = ConsensusTests.Bootstrap(64, 1).Header!;
        LightClientHeader nextHead = ConsensusTests.Bootstrap(96, 1).Header!;

        transport.PublishVerifiedHeads(nextFinalized, nextHead, bootstrapRoot);

        StatusMessageV2 current = source.CurrentStatus;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(held.HeadRoot, Is.EqualTo(headRoot));
            Assert.That(held.HeadSlot, Is.EqualTo(63));
            Assert.That(held.FinalizedRoot, Is.EqualTo(finalizedRoot));
            Assert.That(held.FinalizedEpoch, Is.EqualTo(1));
            Assert.That(current.HeadRoot, Is.EqualTo(SszRoots.HashTreeRoot(nextHead.Beacon!)));
            Assert.That(current.HeadSlot, Is.EqualTo(96));
            Assert.That(current.FinalizedRoot, Is.EqualTo(SszRoots.HashTreeRoot(nextFinalized.Beacon!)));
            Assert.That(current.FinalizedEpoch, Is.EqualTo(2));
            Assert.That(current, Is.Not.SameAs(held));
            Assert.That(fullHeadRoot, Is.Null);
            Assert.That(source.ExecutionInSync, Is.False);
        }
        current.HeadRoot = Hash256.Zero;
        current.HeadSlot = 999;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.CurrentStatus.HeadRoot, Is.EqualTo(SszRoots.HashTreeRoot(nextHead.Beacon!)));
            Assert.That(source.CurrentStatus.HeadSlot, Is.EqualTo(96));
        }
        clock.SetSlot(121);
        Assert.That(source.CurrentStatus.EarliestAvailableSlot, Is.EqualTo(122));
    }

    private static IBeaconChainStatusSource StatusSource(BeaconPeerTransport transport)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        BeaconP2P host = (BeaconP2P)typeof(BeaconPeerTransport).GetField("_p2p", flags)!.GetValue(transport)!;
        return (IBeaconChainStatusSource)typeof(BeaconP2P).GetField("_statusSource", flags)!.GetValue(host)!;
    }

    [Test]
    public async Task Native_beacon_requests_use_the_transport_peer_admission()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), quicPort: 0);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        BeaconP2P host = (BeaconP2P)typeof(BeaconPeerTransport).GetField("_p2p", flags)!.GetValue(transport)!;
        PeerManager manager = (PeerManager)typeof(BeaconPeerTransport).GetField("_peers", flags)!.GetValue(transport)!;
        IServiceProvider services = (IServiceProvider)typeof(BeaconP2P).GetField("_serviceProvider", flags)!.GetValue(host)!;
        BeaconBlocksByRootProtocolV2 blocks = services.GetRequiredService<BeaconBlocksByRootProtocolV2>();
        Func<PeerId, bool> admitted = (Func<PeerId, bool>)typeof(ReqRespProtocolBase).GetProperty("IsAdmitted", flags)!.GetValue(blocks)!;
        PeerId remote = new Identity().PeerId;
        string address = $"/ip4/127.0.0.1/tcp/9000/p2p/{remote}";

        Assert.That(admitted(remote), Is.False, "an unknown peer must not get access to data requests");
        typeof(PeerManager).GetMethod("ReserveDialingForTest", flags)!.Invoke(manager, [address, null]);
        Assert.That(admitted(remote), Is.False, "a pending admission still needs a valid status exchange");

        StatusProtocolV2 status = services.GetRequiredService<StatusProtocolV2>();
        Action<PeerId, StatusMessageV2> served = (Action<PeerId, StatusMessageV2>)typeof(SingleChunkProtocol<StatusMessageV2, StatusMessageV2>)
            .GetProperty("RequestServed", flags)!.GetValue(status)!;
        IBeaconChainStatusSource statusSource = (IBeaconChainStatusSource)typeof(BeaconP2P).GetField("_statusSource", flags)!.GetValue(host)!;
        served(remote, statusSource.CurrentStatus);
        Assert.That(admitted(remote), Is.True, "the status listener must notify this transport's peer manager");

        typeof(PeerManager).GetMethod("ReleaseReservationForTest", flags)!.Invoke(manager, [address]);
        Assert.That(admitted(remote), Is.False, "ending an unsuccessful admission must revoke data access");
    }

    [Test]
    public void Local_persistence_failure_propagates_without_penalizing_the_peer()
    {
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1));
        Assert.That(async () => await new BeaconPeerTransport.PeerRequests().RequestAsync<string>([peer],
            static (_, _) => Task.FromResult("valid"), static (_, _) => Task.FromException<bool>(new IOException("Disk write failed.")),
            CancellationToken.None), Throws.TypeOf<IOException>().With.Message.EqualTo("Disk write failed."));
        Assert.That(peer.Failures, Is.Empty);
    }

    [Test]
    public async Task Invalid_consensus_data_penalizes_its_peer_and_tries_the_next_one()
    {
        LightClientBootstrap valid = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(valid.Header!.Beacon!);
        LightClientBootstrap invalid = ConsensusTests.Bootstrap(1, 1);
        invalid.CurrentSyncCommitteeBranch![0] = Keccak.Compute("invalid committee proof");
        BootstrapPeer bad = new(invalid);
        BootstrapPeer good = new(valid);

        (LightClientBootstrap? response, _) = await new BeaconPeerTransport.PeerRequests().RequestAsync<LightClientBootstrap>(
            [bad, good], (peer, token) => peer.RequestLightClientBootstrapAsync(checkpoint, token),
            Validate<LightClientBootstrap>(bootstrap => _ = new LightClientStore(ConsensusTests.Spec, checkpoint, bootstrap, 1)), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response, Is.SameAs(valid));
        Assert.That(bad.Failures, Is.EqualTo([PeerFailureReason.ProtocolViolation]));
        Assert.That(good.Failures, Is.Empty);
    }

    [Test]
    public async Task Irrelevant_signed_update_tries_another_peer_without_penalty()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer stale = new(bootstrap, "stale");
        BootstrapPeer current = new(bootstrap, "current");

        (string? selected, _) = await new BeaconPeerTransport.PeerRequests().RequestAsync<string>([stale, current],
            (peer, _) => Task.FromResult(peer.Id), Validate<string>(id =>
            {
                if (id == "stale") throw new IrrelevantLightClientUpdateException();
            }), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(selected, Is.EqualTo("current"));
        Assert.That(stale.Failures, Is.Empty);
        Assert.That(current.Failures, Is.Empty);
    }

    [Test]
    public async Task Poll_with_only_locally_inapplicable_updates_completes_without_penalizing_peers([Values] bool irrelevant)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");

        string? response = await new BeaconPeerTransport.PeerRequests().PollAsync<string>(() => [first, second],
            (peer, _) => Task.FromResult(peer.Id), Validate<string>(_ =>
            {
                if (irrelevant) throw new IrrelevantLightClientUpdateException();
                throw new LightClientLocalStateException("Committee unavailable.");
            }), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response, Is.Null);
        Assert.That(first.Failures, Is.Empty);
        Assert.That(second.Failures, Is.Empty);
    }

    [Test]
    public async Task Optimistic_poll_continues_until_a_peer_advances_the_selected_head(
        [Values] bool invalidFirst, [Values] bool advancingSecond)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        LightClientOptimisticUpdate duplicate = Optimistic(10, participants: 512, key: invalidFirst ? (byte)2 : (byte)1);
        LightClientOptimisticUpdate later = Optimistic(advancingSecond ? 11UL : 10UL);
        List<string> requested = [];
        List<ulong> processed = [];

        LightClientOptimisticUpdate? selected = await new BeaconPeerTransport.PeerRequests().PollAsync<LightClientOptimisticUpdate>(
            () => [first, second], (peer, _) =>
            {
                requested.Add(peer.Id);
                return Task.FromResult(peer == first ? duplicate : later);
            }, (update, _) =>
            {
                ulong before = store.OptimisticHeader.Beacon!.Slot;
                store.Process(update, 12);
                processed.Add(update.AttestedHeader!.Beacon!.Slot);
                return Task.FromResult(store.OptimisticHeader.Beacon!.Slot > before);
            }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(requested, Is.EqualTo(new[] { "first", "second" }));
            Assert.That(processed, Is.EqualTo(invalidFirst ? new[] { later.AttestedHeader!.Beacon!.Slot }
                : new[] { duplicate.AttestedHeader!.Beacon!.Slot, later.AttestedHeader!.Beacon!.Slot }));
            Assert.That(selected, Is.SameAs(advancingSecond ? later : null));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(advancingSecond ? 11UL : 10UL));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1UL));
            Assert.That(store.CurrentMaxParticipants, Is.EqualTo(invalidFirst ? 342 : 512));
            Assert.That(first.Failures, Is.EqualTo(invalidFirst ? new[] { PeerFailureReason.ProtocolViolation } : []));
            Assert.That(second.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task Valid_finality_without_finalized_head_advancement_remains_acceptable()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        LightClientUpdate signed = ConsensusTests.Update(1, 10, 11, 1, participants: 512);
        LightClientFinalityUpdate update = new()
        {
            AttestedHeader = signed.AttestedHeader,
            FinalizedHeader = signed.FinalizedHeader,
            FinalityBranch = signed.FinalityBranch,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        };
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        List<string> requested = [];

        Task<LightClientFinalityUpdate> Request(IBeaconSyncPeer peer, CancellationToken _)
        {
            requested.Add(peer.Id);
            return Task.FromResult(update);
        }

        BeaconPeerTransport.PeerRequests requests = new();
        LightClientFinalityUpdate? selected = await requests.PollAsync(
            () => [first, second], Request, Validate<LightClientFinalityUpdate>(value => store.Process(value, 12)), CancellationToken.None);

        LightClientUpdate? retained = store.BestUpdate;
        Assert.That(retained?.FinalizedHeader?.Beacon, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(update));
            Assert.That(requested, Is.EqualTo(new[] { "first" }));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1UL));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10UL));
            Assert.That(store.CurrentMaxParticipants, Is.EqualTo(512));
            Assert.That(retained!.FinalizedHeader!.Beacon!.Slot, Is.EqualTo(1UL));
            Assert.That(first.Failures, Is.Empty);
            Assert.That(second.Failures, Is.Empty);
        }

        selected = await requests.PollAsync(() => [first, second], Request,
            Validate<LightClientFinalityUpdate>(value => store.Process(value, 12)), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(update));
            Assert.That(requested, Is.EqualTo(new[] { "first", "second" }));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10));
            Assert.That(first.Failures, Is.Empty);
            Assert.That(second.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task Finality_repair_tries_another_supplier_after_a_valid_nonprogressing_reply()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1);
        store.Process(ConsensusTests.Update(2, 3, 4, 1), 4);
        BootstrapPeer lagging = new(bootstrap, "lagging"), current = new(bootstrap, "current");
        LightClientUpdate replay = ConsensusTests.Update(2, 4, 5, 1), later = ConsensusTests.Update(5, 6, 7, 1);
        List<string> requested = [];

        LightClientFinalityUpdate? response = await new BeaconPeerTransport.PeerRequests().PollAsync<LightClientFinalityUpdate>(
            () => [lagging, current], (peer, _) =>
            {
                requested.Add(peer.Id);
                LightClientUpdate signed = ReferenceEquals(peer, lagging) ? replay : later;
                return Task.FromResult(new LightClientFinalityUpdate
                {
                    AttestedHeader = signed.AttestedHeader,
                    FinalizedHeader = signed.FinalizedHeader,
                    FinalityBranch = signed.FinalityBranch,
                    SyncAggregate = signed.SyncAggregate,
                    SignatureSlot = signed.SignatureSlot,
                });
            }, (update, _) =>
            {
                ulong before = store.FinalizedHeader.Beacon!.Slot;
                store.Process(update, 7);
                return Task.FromResult(store.FinalizedHeader.Beacon!.Slot > before);
            }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response?.FinalizedHeader?.Beacon?.Slot, Is.EqualTo(5));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(5));
            Assert.That(requested, Is.EqualTo(new[] { "lagging", "current" }));
            Assert.That(lagging.Failures, Is.Empty);
            Assert.That(current.Failures, Is.Empty);
        }
    }

    [Test]
    public void Cancellation_after_nonadvancing_processing_does_not_query_or_penalize_another_peer([Values] bool lastPeer)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        LightClientOptimisticUpdate duplicate = Optimistic(10, participants: 512);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        using CancellationTokenSource caller = new();
        List<string> requested = [];

        Task<LightClientOptimisticUpdate?> poll = new BeaconPeerTransport.PeerRequests().PollAsync<LightClientOptimisticUpdate>(
            () => lastPeer ? [first] : [first, second], (peer, _) =>
            {
                requested.Add(peer.Id);
                return Task.FromResult(duplicate);
            }, (update, _) =>
            {
                ulong before = store.OptimisticHeader.Beacon!.Slot;
                store.Process(update, 12);
                caller.Cancel();
                return Task.FromResult(store.OptimisticHeader.Beacon!.Slot > before);
            }, caller.Token);

        Assert.That(async () => await poll, Throws.InstanceOf<OperationCanceledException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requested, Is.EqualTo(new[] { "first" }));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10UL));
            Assert.That(store.CurrentMaxParticipants, Is.EqualTo(512));
            Assert.That(first.Failures, Is.Empty);
            Assert.That(second.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task Poll_waits_for_a_reconnecting_peer()
    {
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1));
        IReadOnlyList<IBeaconSyncPeer> peers = [];
        ManualDeadlineClock clock = new();

        Task<string?> poll = new BeaconPeerTransport.PeerRequests(clock).PollAsync<string>(() => peers,
            (value, _) => Task.FromResult(value.Id), static (_, _) => Task.FromResult(true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(poll.IsCompleted, Is.False, "an empty peer snapshot must not end the poll before its deadline");
            Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(1)));
        }
        peers = [peer];
        clock.Expire();
        string? response = await poll;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response, Is.EqualTo(peer.Id));
        Assert.That(peer.Failures, Is.Empty);
    }

    [Test]
    public void Poll_without_peers_observes_caller_cancellation([Values] bool alreadyCanceled)
    {
        using CancellationTokenSource caller = new();
        if (alreadyCanceled) caller.Cancel();
        int snapshots = 0;

        Task<string?> poll = new BeaconPeerTransport.PeerRequests(new ManualDeadlineClock()).PollAsync<string>(() =>
        {
            snapshots++;
            return [];
        }, static (_, _) => Task.FromResult("unreachable"), static (_, _) => Task.FromResult(true), caller.Token);
        caller.Cancel();

        Assert.That(async () => await poll, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(snapshots, Is.EqualTo(alreadyCanceled ? 0 : 1));
    }

    [Test]
    public void Poll_with_only_failed_requests_reports_unavailability()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer peer = new(bootstrap);

        Assert.That(async () => await new BeaconPeerTransport.PeerRequests().PollAsync<string>(() => [peer],
            (_, _) => Task.FromException<string>(new IOException("Request failed.")), static (_, _) => Task.FromResult(true), CancellationToken.None),
            Throws.TypeOf<IOException>());
        Assert.That(peer.Failures, Is.EqualTo([PeerFailureReason.RequestFailed]));
    }

    [Test]
    public async Task Poll_tries_another_peer_when_one_request_exceeds_its_deadline()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer stalled = new(bootstrap, "stalled");
        BootstrapPeer available = new(bootstrap, "available");
        ManualDeadlineClock clock = new();

        Task<string?> poll = new BeaconPeerTransport.PeerRequests(clock).PollAsync<string>(() => [stalled, available], async (peer, token) =>
        {
            if (peer == stalled) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return peer.Id;
        }, static (_, _) => Task.FromResult(true), CancellationToken.None);

        Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(5)));
        clock.Expire();
        string? response = await poll;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response, Is.EqualTo(available.Id));
        Assert.That(stalled.Failures, Is.EqualTo([PeerFailureReason.RequestFailed]));
        Assert.That(available.Failures, Is.Empty);
    }

    [Test]
    public async Task Poll_reaches_a_later_peer_across_overall_deadlines([Values(3, 7, 11)] int slowPeers)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer[] peers = Enumerable.Range(0, slowPeers + 1)
            .Select(index => new BootstrapPeer(bootstrap, index.ToString())).ToArray();
        BootstrapPeer healthy = peers[^1];
        LightClientOptimisticUpdate update = Optimistic(11);
        Channel<IBeaconSyncPeer> started = System.Threading.Channels.Channel.CreateUnbounded<IBeaconSyncPeer>();
        List<string> requested = [];
        LightClientOptimisticUpdate? selected = null;
        ManualDeadlineClock clock = new();
        BeaconPeerTransport.PeerRequests requests = new(clock);

        for (int attempt = 0; attempt < (slowPeers + 2) / 3 + 1 && selected is null; attempt++)
        {
            using CancellationTokenSource overall = new();
            Task<LightClientOptimisticUpdate?> poll = requests.PollAsync(
                () => peers, async (peer, token) =>
                {
                    requested.Add(peer.Id);
                    started.Writer.TryWrite(peer);
                    if (peer != healthy) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return update;
                }, (value, _) => AdvanceOptimistic(store, value), overall.Token);

            for (int request = 0; request < 3; request++)
            {
                IBeaconSyncPeer peer = await started.Reader.ReadAsync();
                if (peer == healthy) break;
                if (request == 2) overall.Cancel();
                else clock.Expire();
            }
            try { selected = await poll; }
            catch (OperationCanceledException) when (overall.IsCancellationRequested) { }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(update), "an overall deadline must not repeatedly restart the same slow prefix");
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(11));
            Assert.That(requested, Is.EqualTo(peers.Select(peer => peer.Id)));
            Assert.That(healthy.Failures, Is.Empty);
            for (int i = 0; i < slowPeers; i++)
                Assert.That(peers[i].Failures, Is.EqualTo(i % 3 == 2 ? Array.Empty<PeerFailureReason>() : [PeerFailureReason.RequestFailed]));
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Parallel_poll_verifies_a_fast_supplier_while_a_slow_owner_cleans_up(
        [Values] bool invalidFirst, CancellationToken token)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer stalled = new(bootstrap, "stalled");
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        LightClientOptimisticUpdate good = Optimistic(11);
        LightClientOptimisticUpdate bad = Optimistic(11, key: 2);
        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> requested = [];
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<LightClientOptimisticUpdate?> poll = new BeaconPeerTransport.PeerRequests(concurrency: 3).PollAsync(
            () => [stalled, first, second], async (peer, cancellation) =>
            {
                requested.Add(peer.Id);
                if (peer != stalled) return invalidFirst && peer == first ? bad : good;
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
                finally
                {
                    canceled.SetResult();
                    await release.Task;
                }
                return good;
            }, async (update, cancellation) =>
            {
                bool advanced = await AdvanceOptimistic(store, update);
                if (advanced) accepted.SetResult();
                return advanced;
            }, stop.Token);
        try
        {
            await accepted.Task.WaitAsync(token);
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(11));
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
                Assert.That(poll.IsCompleted, Is.False, "the valid update is processed before joining the losing owner");
                Assert.That(requested, Is.EqualTo(invalidFirst ? new[] { "stalled", "first", "second" } : ["stalled", "first"]));
                Assert.That(stalled.Failures, Is.Empty, "a superseded network request is not a peer fault");
                Assert.That(first.Failures, Is.EqualTo(invalidFirst ? new[] { PeerFailureReason.ProtocolViolation } : []));
            }
            release.SetResult();
            Assert.That(await poll.WaitAsync(token), Is.SameAs(good));
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await ((Task)poll).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Parallel_request_cancellation_and_local_failure_join_every_owner_without_peer_faults(
        [Values] bool persistenceFailure, CancellationToken token)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer[] peers = [new(bootstrap, "first"), new(bootstrap, "second"), new(bootstrap, "third")];
        Channel<IBeaconSyncPeer> started = System.Threading.Channels.Channel.CreateUnbounded<IBeaconSyncPeer>();
        TaskCompletionSource<string> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int canceling = 0;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<(string? Response, bool SawInapplicable)> request = new BeaconPeerTransport.PeerRequests(concurrency: 3).RequestAsync<string>(peers,
            async (peer, cancellation) =>
            {
                started.Writer.TryWrite(peer);
                try
                {
                    if (peer == peers[0]) return await response.Task.WaitAsync(cancellation);
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                    return peer.Id;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    if (Interlocked.Increment(ref canceling) == (persistenceFailure ? 2 : 3)) canceled.SetResult();
                    await release.Task;
                    throw;
                }
            }, static (_, _) => Task.FromException<bool>(new IOException("Persistence failed.")), stop.Token);
        try
        {
            for (int i = 0; i < 3; i++) await started.Reader.ReadAsync(token);
            if (persistenceFailure) response.SetResult("authenticated");
            else await stop.CancelAsync();
            await canceled.Task.WaitAsync(token);
            Assert.That(request.IsCompleted, Is.False, "the complete request owns all cancellation cleanup");
            release.SetResult();
            if (persistenceFailure)
                Assert.That(async () => await request.WaitAsync(token), Throws.TypeOf<IOException>().With.Message.EqualTo("Persistence failed."));
            else
                Assert.That(async () => await request.WaitAsync(token), Throws.InstanceOf<OperationCanceledException>());
            foreach (BootstrapPeer peer in peers) Assert.That(peer.Failures, Is.Empty);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Poll_keeps_contexts_independent_after_validated_progress([Values] bool advancingFirst)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        BeaconPeerTransport.PeerRequests requests = new();
        LightClientOptimisticUpdate initial = Optimistic(11);
        await requests.PollAsync(() => [first, second], (peer, _) => peer == first
            ? Task.FromException<LightClientOptimisticUpdate>(new IOException("Unavailable.")) : Task.FromResult(initial),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);
        List<IBeaconSyncPeer> requested = [];
        LightClientOptimisticUpdate later = Optimistic(12);

        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [first, second], (peer, _) =>
        {
            requested.Add(peer);
            return Task.FromResult(peer == first && !advancingFirst ? initial : later);
        }, (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(later));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(12));
            Assert.That(requested, Is.EqualTo(advancingFirst ? new[] { first } : [first, second]));
            Assert.That(first.Failures, Is.EqualTo([PeerFailureReason.RequestFailed]));
            Assert.That(second.Failures, Is.Empty);
        }

        requested.Clear();
        LightClientOptimisticUpdate next = Optimistic(13);
        BeaconPeerTransport.PeerRequests otherContext = new();
        selected = await otherContext.PollAsync(() => [first, second], (peer, _) =>
        {
            requested.Add(peer);
            return Task.FromResult(next);
        }, (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(next));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(13));
            Assert.That(requested, Is.EqualTo(new[] { first }));
        }
    }

    [Test]
    public async Task Nonadvancing_responses_complete_a_rotation_without_penalty()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer second = new(bootstrap, "second");
        BeaconPeerTransport.PeerRequests requests = new();
        LightClientOptimisticUpdate duplicate = Optimistic(10);
        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [first, second], (_, _) => Task.FromResult(duplicate),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);
        Assert.That(selected, Is.Null);
        List<IBeaconSyncPeer> requested = [];
        LightClientOptimisticUpdate later = Optimistic(11);

        selected = await requests.PollAsync(() => [first, second], (peer, _) =>
        {
            requested.Add(peer);
            return Task.FromResult(later);
        }, (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(later));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(11));
            Assert.That(requested, Is.EqualTo(new[] { first }));
            Assert.That(first.Failures, Is.Empty);
            Assert.That(second.Failures, Is.Empty);
        }
    }

    [Test]
    public async Task Poll_uses_the_current_snapshot_after_the_last_attempted_peer_is_replaced([Values] bool sameIdentity)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer first = new(bootstrap, "first");
        BootstrapPeer old = new(bootstrap, "old");
        BootstrapPeer replacement = new(bootstrap, sameIdentity ? "old" : "replacement");
        BeaconPeerTransport.PeerRequests requests = new();
        await requests.PollAsync(() => [first, old], (peer, _) => peer == first
            ? Task.FromException<LightClientOptimisticUpdate>(new IOException("Unavailable.")) : Task.FromResult(Optimistic(11)),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);
        List<IBeaconSyncPeer> requested = [];
        LightClientOptimisticUpdate later = Optimistic(12);

        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [replacement, first], (peer, _) =>
        {
            requested.Add(peer);
            return peer == replacement ? Task.FromResult(later)
                : Task.FromException<LightClientOptimisticUpdate>(new IOException("Unavailable."));
        }, (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.SameAs(later));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(12));
            Assert.That(requested, Is.EqualTo(sameIdentity ? new[] { first, replacement } : [replacement]));
            Assert.That(old.Failures, Is.Empty);
            Assert.That(replacement.Failures, Is.Empty);
        }
    }

    [Test]
    public void Caller_cancellation_does_not_penalize_a_peer()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer peer = new(bootstrap);
        using CancellationTokenSource caller = new();

        Task<(string? Response, bool SawInapplicable)> request = new BeaconPeerTransport.PeerRequests(new ManualDeadlineClock()).RequestAsync<string>(
            [peer], async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "unreachable";
            }, static (_, _) => Task.FromResult(true), caller.Token);
        caller.Cancel();

        Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>()
            .With.Property(nameof(OperationCanceledException.CancellationToken)).EqualTo(caller.Token));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.IsCanceled, Is.True);
            Assert.That(peer.Failures, Is.Empty);
        }
    }

    [TestCase(1UL, 2UL, 3UL, 4UL, 3UL)]
    [TestCase(8192UL, 8193UL, 8194UL, 8195UL, 8195UL)]
    [TestCase(16384UL, 16385UL, 16386UL, 16387UL, 16387UL)]
    public async Task Valid_update_inapplicable_to_local_clock_or_committee_does_not_penalize_peer(
        ulong referenceBootstrapSlot, ulong finalizedSlot, ulong attestedSlot, ulong signatureSlot, ulong localSlot)
    {
        LightClientUpdate update = ConsensusTests.Update(finalizedSlot, attestedSlot, signatureSlot, 1);
        LightClientBootstrap referenceBootstrap = ConsensusTests.Bootstrap(referenceBootstrapSlot, 1);
        LightClientStore reference = new(ConsensusTests.Spec,
            SszRoots.HashTreeRoot(referenceBootstrap.Header!.Beacon!), referenceBootstrap, signatureSlot);
        reference.Process(update, signatureSlot);

        LightClientBootstrap localBootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore local = new(ConsensusTests.Spec,
            SszRoots.HashTreeRoot(localBootstrap.Header!.Beacon!), localBootstrap, 1);
        BootstrapPeer peer = new(localBootstrap);

        (LightClientUpdate? response, _) = await new BeaconPeerTransport.PeerRequests().RequestAsync<LightClientUpdate>(
            [peer], (_, _) => Task.FromResult(update), Validate<LightClientUpdate>(value => local.Process(value, localSlot)), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(reference.FinalizedHeader.Beacon!.Slot, Is.EqualTo(finalizedSlot));
        Assert.That(response, Is.Null);
        Assert.That(peer.Failures, Is.Empty);
        Assert.That(local.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
    }

    [TestCase(0UL)]
    [TestCase(8194UL)]
    public async Task Locally_inapplicable_checkpoint_does_not_penalize_peer(ulong currentSlot)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        BootstrapPeer peer = new(bootstrap);

        (LightClientBootstrap? response, _) = await new BeaconPeerTransport.PeerRequests().RequestAsync<LightClientBootstrap>(
            [peer], (value, token) => value.RequestLightClientBootstrapAsync(checkpoint, token),
            Validate<LightClientBootstrap>(value => _ = new LightClientStore(ConsensusTests.Spec, checkpoint, value, currentSlot)), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response, Is.Null);
        Assert.That(peer.Failures, Is.Empty);
    }

    public enum ProtocolAdvertisement { Unknown, Empty, OtherProtocol, Matching }

    [Test]
    public async Task Requests_skip_peers_that_advertise_no_support_for_the_requested_protocol(
        [Range(0, 3)] int kind, [Values] ProtocolAdvertisement advertisement)
    {
        string protocol = ProtocolId(kind);
        BootstrapPeer peer = new(ConsensusTests.Bootstrap(1, 1))
        {
            AdvertisedProtocols = advertisement switch
            {
                ProtocolAdvertisement.Unknown => null,
                ProtocolAdvertisement.Empty => [],
                ProtocolAdvertisement.OtherProtocol => [ProtocolId((kind + 1) % 4)],
                _ => [protocol],
            },
        };
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(peer, PeerDirection.Outbound);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);
        int attempted = 0;
        bool selected = kind switch
        {
            0 => await RequestAsync(ConsensusTests.Bootstrap(1, 1)),
            1 => await RequestAsync(ConsensusTests.Update(1, 13, 14, 1)),
            2 => await RequestAsync(new LightClientFinalityUpdate { AttestedHeader = Optimistic(13).AttestedHeader }),
            _ => await RequestAsync(Optimistic(13)),
        };
        bool supported = advertisement is ProtocolAdvertisement.Unknown or ProtocolAdvertisement.Matching;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(attempted, Is.EqualTo(supported ? 1 : 0));
        Assert.That(selected, Is.EqualTo(supported));
        Assert.That(peer.Failures, Is.Empty);
        Assert.That(providers.Maintain(Connected([peer])).Recycle, Is.Null);

        async Task<bool> RequestAsync<T>(T response) where T : class
        {
            (T? actual, _) = await requests.RequestAsync<T>([peer], (_, _) =>
            {
                attempted++;
                return Task.FromResult(response);
            }, (_, _) => Task.FromResult(true), CancellationToken.None);
            return actual is not null;
        }
    }

    [Test]
    public async Task Failed_protocols_back_off_without_blocking_another_protocol_or_retrying_early(
        [Values("unavailable", "refused", "timeout")] string failureKind)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer peer = new(bootstrap);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(peer, PeerDirection.Outbound);
        providers.RecordValidated(peer, bootstrap);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);
        int attempts = 0;
        Exception failure = failureKind == "unavailable" ? BootstrapUnavailable() : new EndOfStreamException("Channel refused the request.");
        Task<(LightClientOptimisticUpdate? Response, bool SawInapplicable)> failing = requests.RequestAsync<LightClientOptimisticUpdate>([peer], async (_, token) =>
        {
            attempts++;
            if (failureKind == "timeout") await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw failure;
        }, (_, _) => Task.FromResult(true), CancellationToken.None);
        if (failureKind == "timeout") clock.Expire();
        await failing;
        LightClientOptimisticUpdate expected = Optimistic(13);

        Assert.That(await RequestAsync(), Is.Null);
        clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(1));
        Assert.That(await RequestAsync(), Is.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(providers.CanRequest<LightClientBootstrap>(peer), Is.True);
            Assert.That(providers.CanRequest<LightClientOptimisticUpdate>(peer), Is.False);
            Assert.That(attempts, Is.EqualTo(1));
        }

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(await RequestAsync(), Is.SameAs(expected));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(attempts, Is.EqualTo(2));
        Assert.That(providers.CanRequest<LightClientOptimisticUpdate>(peer), Is.True);
        Assert.That(peer.Failures, Is.EqualTo(failureKind == "unavailable" ? Array.Empty<PeerFailureReason>() : [PeerFailureReason.RequestFailed]));

        async Task<LightClientOptimisticUpdate?> RequestAsync()
        {
            (LightClientOptimisticUpdate? response, _) = await requests.RequestAsync<LightClientOptimisticUpdate>([peer], (_, _) =>
            {
                attempts++;
                return Task.FromResult(expected);
            }, (_, _) => Task.FromResult(true), CancellationToken.None);
            return response;
        }
    }

    [Test]
    public void Validated_data_or_a_replacement_session_clears_protocol_retry_backoff([Values] bool replacement)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer old = new(ConsensusTests.Bootstrap(1, 1), "supplier");
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(old, PeerDirection.Outbound);
        providers.Failed<LightClientOptimisticUpdate>(old);
        Assert.That(providers.CanRequest<LightClientOptimisticUpdate>(old), Is.False);

        BootstrapPeer current = replacement ? new(ConsensusTests.Bootstrap(1, 1), old.Id) : old;
        if (replacement) providers.Admit(current, PeerDirection.Outbound);
        else providers.RecordValidated(current, Optimistic(13));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(providers.CanRequest<LightClientOptimisticUpdate>(current), Is.True);
        if (replacement) Assert.That(providers.CanRequest<LightClientOptimisticUpdate>(old), Is.False);
    }

    private static string ProtocolId(int kind) => kind switch
    {
        0 => new LightClientBootstrapProtocol(ConsensusTests.Spec).Id,
        1 => new LightClientUpdatesByRangeProtocol(ConsensusTests.Spec).Id,
        2 => new LightClientFinalityUpdateProtocol(ConsensusTests.Spec).Id,
        _ => new LightClientOptimisticUpdateProtocol(ConsensusTests.Spec).Id,
    };

    [Test]
    public async Task Bootstrap_supplier_is_preferred_for_optimistic_polling_before_it_has_a_fresh_head()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        BootstrapPeer unknown = new(bootstrap, "unknown");
        BootstrapPeer supplier = new(bootstrap, "supplier");
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(unknown, PeerDirection.Outbound);
        providers.Admit(supplier, PeerDirection.Outbound);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);
        await requests.RequestAsync<LightClientBootstrap>([supplier], (peer, token) => peer.RequestLightClientBootstrapAsync(
            SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), token), Validate<LightClientBootstrap>(value =>
                _ = new LightClientStore(ConsensusTests.Spec, SszRoots.HashTreeRoot(value.Header!.Beacon!), value, 14)), CancellationToken.None);
        List<IBeaconSyncPeer> requested = [];
        LightClientOptimisticUpdate expected = Optimistic(13);

        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [unknown, supplier], (peer, _) =>
        {
            requested.Add(peer);
            return Task.FromResult(expected);
        }, Validate<LightClientOptimisticUpdate>(value =>
            new LightClientStore(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 14).Process(value, 14)), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(selected, Is.SameAs(expected));
        Assert.That(requested, Is.EqualTo(new[] { supplier }));
        Assert.That(unknown.Failures, Is.Empty);
    }

    [Test]
    public async Task Validated_fresh_duplicate_retains_supplier_preference_without_advancing_the_store()
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer unknown = new(bootstrap, "unknown");
        BootstrapPeer supplier = new(bootstrap, "supplier");
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(unknown, PeerDirection.Outbound);
        providers.Admit(supplier, PeerDirection.Outbound);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);

        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [supplier], (_, _) => Task.FromResult(Optimistic(10)),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(selected, Is.Null);
        Assert.That(providers.Preferred<LightClientOptimisticUpdate>([unknown, supplier], 0), Is.EqualTo(1));
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10));
        Assert.That(supplier.Failures, Is.Empty);
    }

    [Test]
    public async Task Unverified_or_old_data_does_not_establish_a_current_supplier([Values] bool invalid)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer supplier = new(bootstrap);
        ManualDeadlineClock clock = new();
        clock.SetSlot(25);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(supplier, PeerDirection.Outbound);
        LightClientOptimisticUpdate update = Optimistic(invalid ? 11UL : 10UL);
        if (invalid) update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(new byte[96]);

        await new BeaconPeerTransport.PeerRequests(clock, providers: providers).RequestAsync([supplier], (_, _) => Task.FromResult(update),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(providers.Preferred<LightClientOptimisticUpdate>([supplier], 0), Is.EqualTo(-1));
        Assert.That(providers.Maintain([]).Reconnect, Is.Null);
        Assert.That(supplier.Failures, Is.EqualTo(invalid ? [PeerFailureReason.ProtocolViolation] : Array.Empty<PeerFailureReason>()));
    }

    [Test]
    public void Supplier_credit_belongs_to_the_current_session()
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer old = new(ConsensusTests.Bootstrap(1, 1), "same-identity");
        BootstrapPeer replacement = new(ConsensusTests.Bootstrap(1, 1), old.Id);
        providers.Admit(old, PeerDirection.Outbound);
        providers.RecordValidated(old, Optimistic(13));
        providers.Admit(replacement, PeerDirection.Outbound);
        providers.RecordValidated(old, Optimistic(13));

        Assert.That(providers.Preferred<LightClientOptimisticUpdate>([old, replacement], 0), Is.EqualTo(-1));
        providers.RecordValidated(replacement, Optimistic(13));
        Assert.That(providers.Preferred<LightClientOptimisticUpdate>([old, replacement], 0), Is.EqualTo(1));
    }

    [Test]
    public void Request_failure_clears_only_its_protocol_preference()
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer supplier = new(ConsensusTests.Bootstrap(1, 1));
        providers.Admit(supplier, PeerDirection.Outbound);
        providers.RecordValidated(supplier, ConsensusTests.Bootstrap(1, 1));
        providers.RecordValidated(supplier, ConsensusTests.Update(1, 13, 14, 1));
        providers.Failed<LightClientFinalityUpdate>(supplier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(providers.Preferred<LightClientFinalityUpdate>([supplier], 0), Is.EqualTo(-1));
            Assert.That(providers.Preferred<LightClientOptimisticUpdate>([supplier], 0), Is.Zero);
        }
        providers.RecordValidated(supplier, new LightClientFinalityUpdate { AttestedHeader = Optimistic(13).AttestedHeader });
        Assert.That(providers.Preferred<LightClientFinalityUpdate>([supplier], 0), Is.Zero);
    }

    [Test]
    public async Task Unavailable_optional_data_changes_supplier_selection_without_a_peer_fault(
        [Values] bool wrapped, [Values(ReqRespFraming.ResponseCode.ResourceUnavailable, ReqRespFraming.ResponseCode.InvalidRequest)] byte responseCode)
    {
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = OptimisticStore(bootstrap);
        BootstrapPeer unavailable = new(bootstrap, "unavailable");
        BootstrapPeer available = new(bootstrap, "available");
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        providers.Admit(unavailable, PeerDirection.Outbound);
        providers.Admit(available, PeerDirection.Outbound);
        providers.RecordValidated(unavailable, bootstrap);
        Exception failure = new Eth2ReqRespException("Data unavailable.", responseCode);
        if (wrapped) failure = new AggregateException(failure);
        LightClientOptimisticUpdate update = Optimistic(11);
        BeaconPeerTransport.PeerRequests requests = new(clock, providers: providers);
        await requests.RequestAsync<LightClientOptimisticUpdate>([unavailable], (_, _) => Task.FromException<LightClientOptimisticUpdate>(failure),
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);
        List<IBeaconSyncPeer> requested = [];

        LightClientOptimisticUpdate? selected = await requests.PollAsync(() => [unavailable, available], (peer, _) =>
            {
                requested.Add(peer);
                return peer == unavailable ? Task.FromException<LightClientOptimisticUpdate>(failure) : Task.FromResult(update);
            },
            (value, _) => AdvanceOptimistic(store, value), CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(selected, Is.SameAs(update));
        Assert.That(requested, Is.EqualTo(new[] { available }), "a failed candidate must not override the next peer rotation");
        Assert.That(providers.Preferred<LightClientOptimisticUpdate>([unavailable], 0), Is.EqualTo(-1));
        Assert.That(unavailable.Failures, Is.EqualTo(responseCode == ReqRespFraming.ResponseCode.ResourceUnavailable
            ? Array.Empty<PeerFailureReason>() : [PeerFailureReason.RequestFailed]));
        Assert.That(available.Failures, Is.Empty);
    }

    [Test]
    public void Successful_supplier_addresses_are_retained_with_a_fixed_capacity()
    {
        ManualDeadlineClock clock = new();
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(33);
        for (int i = 0; i < peers.Length; i++)
        {
            clock.SetSlot((ulong)i + 1);
            providers.Admit(peers[i], PeerDirection.Outbound);
            providers.RecordValidated(peers[i], ConsensusTests.Bootstrap(1, 1));
        }
        List<string> redialed = [];
        for (int i = 0; i < peers.Length; i++)
        {
            string? address = providers.Maintain([]).Reconnect;
            if (address is not null) redialed.Add(address);
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(redialed, Has.Count.EqualTo(32));
        Assert.That(redialed, Does.Not.Contain(peers[0].Id));
        Assert.That(redialed.Distinct().Count(), Is.EqualTo(32));
        Assert.That(providers.Preferred<LightClientBootstrap>([peers[0]], 0), Is.EqualTo(-1));
    }

    [Test]
    public void Admission_churn_evicts_an_unproductive_record_before_a_fresh_supplier()
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(33);
        providers.Admit(peers[0], PeerDirection.Outbound);
        providers.RecordValidated(peers[0], Optimistic(13));

        foreach (BootstrapPeer peer in peers.Skip(1)) providers.Admit(peer, PeerDirection.Outbound);

        Assert.That(providers.Preferred<LightClientOptimisticUpdate>(peers, 0), Is.Zero);
    }

    [Test]
    public void Supplier_search_preserves_fresh_gossip_after_rpc_failure_and_redials_only_outbound_addresses(
        [Values(PeerDirection.Inbound, PeerDirection.Outbound)] PeerDirection supplierDirection)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        PeerId source = new Identity().PeerId;
        BootstrapPeer[] peers = ProviderPeers(16, source.ToString());
        for (int i = 0; i < peers.Length; i++) providers.Admit(peers[i], i == 0 ? supplierDirection : PeerDirection.Outbound);
        PeerRecord[] connected = Connected(peers);
        connected[0] = connected[0] with { Direction = supplierDirection };
        Assert.That(providers.Maintain(connected), Is.EqualTo(((IBeaconSyncPeer?)null, (string?)null)), "new peers need time to supply data");
        clock.SetSlot(14);
        providers.RecordGossip(source, 13);
        providers.Failed<LightClientOptimisticUpdate>(peers[0]);

        (IBeaconSyncPeer? recycle, _) = providers.Maintain(connected);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recycle, Is.Not.Null.And.Not.SameAs(peers[0]));
            Assert.That(providers.Preferred<LightClientOptimisticUpdate>(peers, 0), Is.EqualTo(-1), "gossip does not prove request support");
        }
        PeerRecord[] disconnected = connected[1..];
        string? redialAddress = supplierDirection == PeerDirection.Outbound ? peers[0].Id : null;
        Assert.That(providers.Maintain(disconnected).Reconnect, Is.EqualTo(redialAddress), "an observed inbound endpoint is not a listening address");
        Assert.That(providers.Maintain(disconnected).Reconnect, Is.Null, "redial goes through a bounded retry cadence");
        clock.SetSlot(17);
        Assert.That(providers.Maintain(disconnected).Reconnect, Is.EqualTo(redialAddress));
        clock.Advance(TimeSpan.FromHours(24));
        Assert.That(providers.Maintain(disconnected).Reconnect, Is.Null, "disconnected addresses expire instead of being retained indefinitely");
    }

    [TestCase(15, false, 0)]
    [TestCase(15, true, 0)]
    [TestCase(15, true, 1)]
    [TestCase(15, true, 3)]
    [TestCase(15, true, 4)]
    [TestCase(16, false, 0)]
    [TestCase(16, false, 1)]
    [TestCase(16, false, 3)]
    [TestCase(16, false, 4)]
    public void Supplier_search_counts_admission_reservations_and_preserves_fresh_verified_sources(
        int connectedPeers, bool connectingPeer, int freshSuppliers)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(connectedPeers + (connectingPeer ? 1 : 0));
        BootstrapPeer[] admitted = peers[..connectedPeers];
        foreach (BootstrapPeer peer in admitted) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(14);
        for (int i = 0; i < admitted.Length; i++) providers.RecordValidated(admitted[i], Optimistic(i < freshSuppliers ? 13UL : 3UL));
        PeerRecord[] occupied = Connected(peers);
        if (connectingPeer) occupied[^1] = occupied[^1] with { State = PeerConnectionState.Connecting };

        (IBeaconSyncPeer? recycle, string? reconnect) = providers.Maintain(occupied);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(reconnect, Is.Null);
        if (admitted.Length < 16) Assert.That(recycle, Is.Null);
        else Assert.That(admitted.Skip(freshSuppliers), Does.Contain(recycle));
    }

    [Test]
    public void Gossip_progress_does_not_expire_request_suppliers_between_healthy_repair_polls()
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        PeerId gossipSource = new Identity().PeerId;
        BootstrapPeer[] peers = ProviderPeers(16, gossipSource.ToString());
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(4);
        providers.RecordValidated(peers[1], Optimistic(3));
        providers.RecordValidated(peers[2], Optimistic(3));
        providers.RecordValidated(peers[3], Optimistic(3));
        foreach (BootstrapPeer peer in peers.Skip(4)) providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        clock.SetSlot(9);
        providers.RecordGossip(gossipSource, 8);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(providers.Maintain(Connected(peers)).Recycle, Is.Not.Null.And.Not.SameAs(peers[0])
                .And.Not.SameAs(peers[1]).And.Not.SameAs(peers[2]).And.Not.SameAs(peers[3]),
                "gossip and optimistic suppliers remain useful while finality request suppliers are missing");
            Assert.That(providers.Preferred<LightClientOptimisticUpdate>(peers, 0), Is.EqualTo(1));
        }
        providers.Failed<LightClientOptimisticUpdate>(peers[1]);
        providers.Failed<LightClientOptimisticUpdate>(peers[2]);
        Assert.That(providers.Maintain(Connected(peers)).Recycle, Is.SameAs(peers[1]));
    }

    [Test]
    public void Valid_older_updates_do_not_erase_recent_supplier_credit([Values] bool gossip)
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        PeerId source = new Identity().PeerId;
        BootstrapPeer[] peers = ProviderPeers(16, source.ToString());
        foreach (BootstrapPeer peer in peers) providers.Admit(peer, PeerDirection.Outbound);
        clock.SetSlot(14);
        foreach (BootstrapPeer peer in peers.Skip(1)) providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        LightClientStore store = OptimisticStore(ConsensusTests.Bootstrap(1, 1));

        foreach (ulong slot in new[] { 13UL, 3UL })
        {
            LightClientOptimisticUpdate update = Optimistic(slot);
            store.Process(update, 14);
            if (gossip) providers.RecordGossip(source, slot);
            else providers.RecordValidated(peers[0], update);
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(13), "the older update is valid but does not advance consensus");
        Assert.That(providers.Maintain(Connected(peers)).Recycle, Is.Not.Null.And.Not.SameAs(peers[0]));
        Assert.That(providers.Preferred<LightClientOptimisticUpdate>(peers, 0), Is.EqualTo(gossip ? 1 : 0));
    }

    [Test]
    public async Task Recycling_an_old_session_cannot_drop_its_replacement_or_record_a_fault([Values] bool replaceSession)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        await using BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), quicPort: 0);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        PeerManager manager = (PeerManager)typeof(BeaconPeerTransport).GetField("_peers", flags)!.GetValue(transport)!;
        string id = new Identity().PeerId.ToString();
        string address = $"/ip4/127.0.0.1/tcp/9000/p2p/{id}";
        ISession oldSession = Substitute.For<ISession>();
        IBeaconSyncPeer old = Add(oldSession);
        ISession currentSession = replaceSession ? Substitute.For<ISession>() : oldSession;
        if (replaceSession) Add(currentSession);

        await manager.RecyclePeerAsync(old, "seeking another supplier", CancellationToken.None);

        Assert.That(manager.PeerCount, Is.EqualTo(replaceSession ? 1 : 0));
        if (replaceSession)
        {
            await oldSession.DidNotReceive().DisconnectAsync();
            await currentSession.DidNotReceive().DisconnectAsync();
            Assert.That(manager.GetPeerDiagnostics(), Is.Empty);
        }
        else
        {
            await oldSession.Received(1).DisconnectAsync();
            PeerManager.PeerDiagnostics diagnostics = manager.GetPeerDiagnostics().Single();
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(diagnostics.LastDisconnectReason, Is.EqualTo("TooManyPeers"));
            Assert.That(diagnostics.FailuresReported, Is.Zero);
            Assert.That(diagnostics.Banned, Is.False);
        }

        IBeaconSyncPeer Add(ISession session) => (IBeaconSyncPeer)typeof(PeerManager).GetMethod("AddPeerForTest", flags)!
            .Invoke(manager, [session, address, null, true])!;
    }

    [Test]
    public void Supplier_dial_hints_survive_restart_without_restoring_trust([Values] bool quic, [Values] bool gossip)
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer(quic);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock, metadata: db);
        providers.Admit(peer, PeerDirection.Outbound);
        if (gossip) providers.RecordGossip(Multiformats.Address.Multiaddress.Decode(peer.Id).GetPeerId()!, 13);
        else providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        providers.FlushHints();
        byte[] saved = db.Get(HintKey)!;
        ManualDeadlineClock restart = new();
        restart.SetSlot(14);
        restart.Advance(TimeSpan.FromMinutes(11));
        restart.ResetTimestamp();

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, restart, metadata: db);
        Assert.That(restored.Preferred<LightClientBootstrap>([peer], 0), Is.EqualTo(-1), "import does not admit a session");
        restored.Admit(peer, PeerDirection.Outbound);
        string? occupied = restored.Maintain(Connected([peer])).Reconnect;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Preferred<LightClientBootstrap>([peer], 0), Is.EqualTo(-1));
            Assert.That(restored.Preferred<LightClientOptimisticUpdate>([peer], 0), Is.EqualTo(-1));
            Assert.That(occupied, Is.Null, "an occupied identity is not redialed");
        }
        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(peer.Id));
        restored.FlushHints();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Get(HintKey), Is.EqualTo(saved), "import and a redial must not extend authenticated useful time");
            Assert.That(db.WritesCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Supplier_hints_require_current_outbound_authenticated_use(
        [Values] PeerDirection direction, [Values] bool replaced, [Values] bool validated)
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer old = HintPeer();
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock, metadata: db);
        providers.Admit(old, direction);
        if (replaced) providers.Admit(new BootstrapPeer(ConsensusTests.Bootstrap(1, 1), old.Id), direction);
        if (validated) providers.RecordValidated(old, ConsensusTests.Bootstrap(1, 1));
        else providers.Failed<LightClientBootstrap>(old);
        providers.FlushHints();

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);

        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(direction == PeerDirection.Outbound && !replaced && validated ? old.Id : null));
    }

    [TestCase(0, true)]
    [TestCase(86400, true)]
    [TestCase(86401, false)]
    [TestCase(-1, false)]
    public void Supplier_hint_import_preserves_the_original_utc_expiry(int ageSeconds, bool retained)
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer();
        LearnHints(db, clock, peer).FlushHints();
        clock.Advance(TimeSpan.FromSeconds(ageSeconds));
        clock.ResetTimestamp();

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);

        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(retained ? peer.Id : null));
    }

    [Test]
    public void Imported_hint_retention_uses_remaining_age_and_monotonic_elapsed_time()
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer();
        LearnHints(db, clock, peer).FlushHints();
        clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(30));
        clock.ResetTimestamp();
        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);
        clock.MoveUtc(TimeSpan.FromDays(-2));
        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(peer.Id));

        clock.Advance(TimeSpan.FromSeconds(31));

        Assert.That(restored.Maintain([]).Reconnect, Is.Null, "UTC rollback cannot extend a loaded hint");
        restored.FlushHints();
        Assert.That(db.Get(HintKey)![36], Is.Zero);
    }

    private static readonly string[] InvalidHintCases =
    [
        "magic", "genesis", "count", "header", "entry", "address", "trailing", "oversize",
        "empty-address", "long-address", "utf8", "future", "negative", "expired", "peer-id", "protocol", "port"
    ];

    [Test]
    public void Invalid_supplier_hint_cache_cannot_supply_a_route([ValueSource(nameof(InvalidHintCases))] string corruption)
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer();
        LearnHints(db, clock, peer).FlushHints();
        byte[] bytes = db.Get(HintKey)!.ToArray();
        long utc = clock.GetUtcNow().ToUnixTimeSeconds();
        switch (corruption)
        {
            case "magic": bytes[0] ^= 1; break;
            case "genesis": bytes[4] ^= 1; break;
            case "count": bytes[36] = 33; break;
            case "header": bytes = bytes[..36]; break;
            case "entry": bytes = bytes[..44]; break;
            case "address": bytes = bytes[..^1]; break;
            case "trailing": bytes = [.. bytes, 0]; break;
            case "oversize": bytes = new byte[33126]; break;
            case "empty-address": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(45), 0); break;
            case "long-address": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(45), 1025); break;
            case "utf8": bytes[47] = 0xff; break;
            case "future": BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(37), utc + 1); break;
            case "negative": BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(37), -1); break;
            case "expired": BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(37), utc - 86401); break;
            case "peer-id": bytes[^1] = (byte)'!'; break;
            case "protocol": Encoding.UTF8.GetBytes(peer.Id.Replace("/tcp/", "/udp/", StringComparison.Ordinal)).CopyTo(bytes.AsSpan(47)); break;
            case "port": Encoding.UTF8.GetBytes(peer.Id.Replace("/9000/", "/0000/", StringComparison.Ordinal)).CopyTo(bytes.AsSpan(47)); break;
            default: throw new ArgumentOutOfRangeException(nameof(corruption));
        }
        db.Set(HintKey, bytes);

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);
        string? reconnect = restored.Maintain([]).Reconnect;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(reconnect, Is.Null);
        Assert.That(restored.Preferred<LightClientBootstrap>([peer], 0), Is.EqualTo(-1));
    }

    [Test]
    public void Duplicate_hint_identities_keep_one_deterministic_route([Values(-1, 0, 1)] int secondNewer)
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer();
        LearnHints(db, clock, peer).FlushHints();
        byte[] first = db.Get(HintKey)!.ToArray();
        long utc = clock.GetUtcNow().ToUnixTimeSeconds();
        BinaryPrimitives.WriteInt64BigEndian(first.AsSpan(37), utc - 2);
        byte[] second = first[37..];
        BinaryPrimitives.WriteInt64BigEndian(second, utc - 2 + secondNewer);
        string alternate = peer.Id.Replace("/9000/", "/9001/", StringComparison.Ordinal);
        Encoding.UTF8.GetBytes(alternate).CopyTo(second.AsSpan(10));
        byte[] duplicate = [.. first, .. second];
        duplicate[36] = 2;
        db.Set(HintKey, duplicate);

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);

        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(secondNewer > 0 ? alternate : peer.Id));
        Assert.That(restored.Maintain([]).Reconnect, Is.Null, "the same identity cannot occupy two hint slots");
    }

    [Test]
    public void Persisted_supplier_hints_remain_bounded_and_rotate_each_untried_identity()
    {
        using MemDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer[] peers = Enumerable.Range(0, 33).Select(_ => HintPeer()).ToArray();
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock, metadata: db);
        foreach (BootstrapPeer peer in peers)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            providers.Admit(peer, PeerDirection.Outbound);
            providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        }
        providers.FlushHints();
        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);
        List<string?> requested = [];
        for (int i = 0; i < 33; i++) requested.Add(restored.Maintain([]).Reconnect);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(db.Get(HintKey)!.Length, Is.LessThanOrEqualTo(33125));
        Assert.That(db.Get(HintKey)![36], Is.EqualTo(32));
        Assert.That(requested, Is.EqualTo(peers.Skip(1).Reverse().Select(peer => peer.Id).Append(null)));
    }

    [Test]
    public void Failed_hint_redials_rotate_before_retry_and_new_authenticated_use_restores_priority()
    {
        ManualDeadlineClock clock = new();
        clock.SetSlot(1);
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock);
        BootstrapPeer[] peers = ProviderPeers(3);
        foreach (BootstrapPeer peer in peers.Reverse())
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            providers.Admit(peer, PeerDirection.Outbound);
            providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        }
        List<string?> requested = [];
        for (int i = 0; i < 4; i++)
        {
            requested.Add(providers.Maintain([]).Reconnect);
            clock.Advance(TimeSpan.FromSeconds(15));
        }
        Assert.That(requested, Is.EqualTo(new[] { peers[0].Id, peers[1].Id, peers[2].Id, peers[0].Id }),
            "failed A/B attempts must not repeatedly skip the third route");
        providers.Admit(peers[0], PeerDirection.Outbound);
        providers.RecordValidated(peers[0], ConsensusTests.Bootstrap(1, 1));

        Assert.That(providers.Maintain([]).Reconnect, Is.EqualTo(peers[0].Id), "new authenticated usefulness regains untried priority even during its prior dial cooldown");
    }

    [Test]
    public void Unavailable_hint_storage_does_not_block_current_supplier_learning()
    {
        using HintDb db = new() { FailRead = true };
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer peer = HintPeer();
        BeaconPeerTransport.PeerProviders providers = LearnHints(db, clock, peer);
        Assert.That(providers.Maintain([]).Reconnect, Is.EqualTo(peer.Id));
        providers.FlushHints();
        db.FailRead = false;

        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);

        Assert.That(restored.Maintain([]).Reconnect, Is.EqualTo(peer.Id));
    }

    [Test]
    public void Failed_hint_saves_preserve_last_good_metadata_and_retry_at_a_bounded_cadence()
    {
        using HintDb db = new();
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer first = HintPeer();
        BeaconPeerTransport.PeerProviders providers = LearnHints(db, clock, first);
        providers.FlushHints();
        byte[] saved = db.Get(HintKey)!.ToArray();
        clock.Advance(TimeSpan.FromSeconds(1));
        BootstrapPeer second = HintPeer();
        providers.Admit(second, PeerDirection.Outbound);
        providers.RecordValidated(second, ConsensusTests.Bootstrap(1, 1));
        providers.FlushHints();
        clock.Advance(TimeSpan.FromSeconds(58));
        providers.FlushHints();
        Assert.That(db.Attempts, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        db.Fail = true;
        providers.FlushHints();
        providers.FlushHints();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Attempts, Is.EqualTo(2));
            Assert.That(db.Get(HintKey), Is.EqualTo(saved));
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        db.Fail = false;
        providers.FlushHints();
        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);
        string?[] requested = [restored.Maintain([]).Reconnect, restored.Maintain([]).Reconnect];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Attempts, Is.EqualTo(3));
            Assert.That(requested, Is.EqualTo(new[] { second.Id, first.Id }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Hint_snapshot_acknowledgement_preserves_concurrent_usefulness(
        [Values] bool failWrite, [Values] bool sameIdentity, CancellationToken token)
    {
        using HintDb db = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BootstrapPeer first = HintPeer();
        BeaconPeerTransport.PeerProviders providers = LearnHints(db, clock, first);
        db.Fail = failWrite;
        db.BeforeSave = () => { entered.SetResult(); release.Wait(token); };
        Task save = Task.Run(() => providers.FlushHints(), token);
        BootstrapPeer second = sameIdentity
            ? new BootstrapPeer(ConsensusTests.Bootstrap(1, 1), first.Id.Replace("/9000/", "/9001/", StringComparison.Ordinal))
            : HintPeer();
        try
        {
            await Task.WhenAny(entered.Task, save).WaitAsync(token);
            if (save.IsCompleted) await save;
            Assert.That(entered.Task.IsCompleted, Is.True, "the production snapshot must reach the metadata write");
            clock.Advance(TimeSpan.FromSeconds(1));
            providers.Admit(second, PeerDirection.Outbound);
            providers.RecordValidated(second, ConsensusTests.Bootstrap(1, 1));
        }
        finally { release.Set(); await save; }
        db.BeforeSave = null;
        db.Fail = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        providers.FlushHints();
        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);

        string?[] requested = [restored.Maintain([]).Reconnect, restored.Maintain([]).Reconnect];
        Assert.That(requested, Is.EqualTo(new[] { second.Id, sameIdentity ? null : first.Id }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Beacon_transport_joins_hint_writer_then_flushes_new_usefulness_before_disposal(CancellationToken token)
    {
        using MemColumnsDb<BeaconChainDbColumns> backing = new();
        using HintDb db = new();
        using ManualResetEventSlim release = new();
        using IColumnsDb<BeaconChainDbColumns> columns = Substitute.For<IColumnsDb<BeaconChainDbColumns>>();
        columns.GetColumnDb(Arg.Any<BeaconChainDbColumns>()).Returns(call =>
            (BeaconChainDbColumns)call[0] == BeaconChainDbColumns.Metadata ? db : backing.GetColumnDb((BeaconChainDbColumns)call[0]));
        ManualDeadlineClock clock = new();
        clock.SetSlot(14);
        BeaconPeerTransport transport = new(ConsensusTests.Spec, LimboLogs.Instance, columns, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), time: clock, quicPort: 0);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        BeaconPeerTransport.PeerProviders providers = (BeaconPeerTransport.PeerProviders)typeof(BeaconPeerTransport).GetField("_providers", flags)!.GetValue(transport)!;
        BootstrapPeer first = HintPeer();
        BootstrapPeer second = HintPeer();
        Task? save = null;
        Task? shutdown = null;
        try
        {
            providers.Admit(first, PeerDirection.Outbound);
            providers.RecordValidated(first, ConsensusTests.Bootstrap(1, 1));
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            db.BeforeSave = () => { db.BeforeSave = null; entered.SetResult(); release.Wait(token); };
            save = Task.Run(() => providers.FlushHints(), token);
            typeof(BeaconPeerTransport).GetField("_peerLoop", flags)!.SetValue(transport, save);
            await Task.WhenAny(entered.Task, save).WaitAsync(token);
            if (save.IsCompleted) await save;
            Assert.That(entered.Task.IsCompleted, Is.True, "the owned writer must reach the metadata write");
            clock.Advance(TimeSpan.FromSeconds(1));
            providers.Admit(second, PeerDirection.Outbound);
            providers.RecordValidated(second, ConsensusTests.Bootstrap(1, 1));
            shutdown = transport.DisposeAsync().AsTask();
            Assert.That(shutdown.IsCompleted, Is.False, "shutdown must join the owned writer");
        }
        finally
        {
            release.Set();
            try { await (shutdown ?? transport.DisposeAsync().AsTask()); }
            finally { if (save is not null) await save; }
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        BootstrapPeer late = HintPeer();
        providers.Admit(late, PeerDirection.Outbound);
        providers.RecordValidated(late, ConsensusTests.Bootstrap(1, 1));
        providers.FlushHints();
        BeaconPeerTransport.PeerProviders restored = new(ConsensusTests.Spec, clock, metadata: db);
        string?[] requested = [restored.Maintain([]).Reconnect, restored.Maintain([]).Reconnect, restored.Maintain([]).Reconnect];

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(db.Attempts, Is.EqualTo(2));
        Assert.That(requested, Is.EqualTo(new[] { second.Id, first.Id, null }), "late callbacks cannot save after shutdown");
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Bootstrap_queries_an_admitted_supplier_without_waiting_for_a_pending_request(
        [Values("waiting", "in flight", "interval")] string arrival, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource<LightClientBootstrap> slowResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<LightClientBootstrap>? pendingRequest = null;
        BootstrapSession? pending = arrival == "in flight" ? fixture.Add() : null;
        if (pending is not null)
        {
            pending.Session.DialAsync<LightClientBootstrapProtocol, Hash256, LightClientBootstrap>(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
                .Returns(call => pendingRequest = slowResponse.Task.WaitAsync(call.Arg<CancellationToken>()));
        }

        Task<LightClientBootstrap> bootstrap = fixture.BootstrapAsync(stop.Token);
        try
        {
            Assert.That(fixture.Clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(pending is null ? 3 : 5)));
            BootstrapSession supplier = fixture.Add();
            supplier.Session.DialAsync<LightClientBootstrapProtocol, Hash256, LightClientBootstrap>(Arg.Any<Hash256>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(fixture.Bootstrap));
            if (arrival == "interval") fixture.Clock.Expire();
            else fixture.NotifyPeerAdmitted(supplier.Peer);

            Assert.That(await bootstrap.WaitAsync(token), Is.SameAs(fixture.Bootstrap));
            if (pending is not null)
            {
                Assert.That(pendingRequest?.IsCanceled, Is.True);
                await pending.Session.Received(1).DialAsync<LightClientBootstrapProtocol, Hash256, LightClientBootstrap>(
                    Arg.Any<Hash256>(), Arg.Any<CancellationToken>());
            }
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)bootstrap).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_absence_releases_its_startup_slot_without_a_peer_fault(
        [Values] bool wrapped, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession unavailable = fixture.Add();
        BootstrapSession available = fixture.Add();
        for (int i = 2; i < 16; i++) fixture.Add();
        Assert.That(fixture.Manager.PeerCount, Is.EqualTo(16));
        long before = fixture.Clock.GetTimestamp();
        List<IBeaconSyncPeer> requested = [];
        using CancellationTokenSource capacityStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? capacity = null;
        try
        {
            (LightClientBootstrap? response, _) = await fixture.RequestAsync([unavailable.Peer, available.Peer], (peer, _) =>
            {
                requested.Add(peer);
                return ReferenceEquals(peer, unavailable.Peer)
                    ? Task.FromException<LightClientBootstrap>(BootstrapUnavailable(wrapped))
                    : Task.FromResult(fixture.Bootstrap);
            }, token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.SameAs(fixture.Bootstrap));
                Assert.That(requested, Is.EqualTo(new[] { unavailable.Peer, available.Peer }));
                Assert.That(fixture.Manager.PeerCount, Is.EqualTo(15));
            }
            capacity = fixture.Manager.WaitForAdmissionCapacityAsync(capacityStop.Token);
            Assert.That(capacity.IsCompletedSuccessfully, Is.True, "the actual admission gate must have room before maintenance or grace elapses");
            await capacity;
            await unavailable.Session.Received(1).DisconnectAsync();
            await available.Session.DidNotReceive().DisconnectAsync();
            PeerManager.PeerDiagnostics diagnostics = fixture.Manager.GetPeerDiagnostics().Single();
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(diagnostics.LastDisconnectReason, Is.EqualTo("TooManyPeers"));
            Assert.That(diagnostics.FailuresReported, Is.Zero);
            Assert.That(diagnostics.Banned, Is.False);
            Assert.That(fixture.CanDial(unavailable.Peer.Id), Is.False, "normal endpoint backoff must still apply after release");
            Assert.That(fixture.Clock.GetTimestamp(), Is.EqualTo(before));
            Assert.That(fixture.Manager.GetBestPeers(0), Does.Not.Contain(unavailable.Peer));
            Assert.That(fixture.Manager.GetBestPeers(0), Does.Contain(available.Peer));
        }
        finally
        {
            await capacityStop.CancelAsync();
            if (capacity is not null)
            {
                try { await capacity; }
                catch (OperationCanceledException) when (capacityStop.IsCancellationRequested) { }
            }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_absence_preserves_recent_authenticated_credit_until_it_expires(
        [Values("gossip", "range", "bootstrap")] string credit, [Values] bool expired, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession unavailable = fixture.Add();
        BootstrapSession available = fixture.Add();
        fixture.RecordCredit(unavailable, credit);
        if (expired)
        {
            fixture.Clock.Advance(credit == "gossip"
                ? TimeSpan.FromSeconds(ConsensusTests.Spec.SecondsPerSlot * 11)
                : TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(1));
        }
        List<IBeaconSyncPeer> requested = [];

        (LightClientBootstrap? response, _) = await fixture.RequestAsync([unavailable.Peer, available.Peer], (peer, _) =>
        {
            requested.Add(peer);
            return ReferenceEquals(peer, unavailable.Peer)
                ? Task.FromException<LightClientBootstrap>(BootstrapUnavailable())
                : Task.FromResult(fixture.Bootstrap);
        }, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.SameAs(fixture.Bootstrap));
            Assert.That(requested, Is.EqualTo(new[] { unavailable.Peer, available.Peer }));
            Assert.That(fixture.Manager.PeerCount, Is.EqualTo(expired ? 1 : 2));
        }
        if (expired)
        {
            await unavailable.Session.Received(1).DisconnectAsync();
            Assert.That(fixture.Manager.GetBestPeers(0), Does.Not.Contain(unavailable.Peer));
        }
        else
        {
            await unavailable.Session.DidNotReceive().DisconnectAsync();
            Assert.That(fixture.Manager.GetBestPeers(0), Does.Contain(unavailable.Peer));
        }
        Assert.That(BootstrapAbsenceFixture.Failures(unavailable.Peer), Is.Zero);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_absence_cannot_recycle_a_replacement_admitted_during_the_request(CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession old = fixture.Add();
        BootstrapSession available = fixture.Add();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        List<IBeaconSyncPeer> requested = [];
        Task<(LightClientBootstrap? Response, bool SawInapplicable)> request = fixture.RequestAsync([old.Peer], async (peer, _) =>
        {
            requested.Add(peer);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            throw BootstrapUnavailable();
        }, requestStop.Token);
        try
        {
            await Task.WhenAny(entered.Task, request).WaitAsync(token);
            if (request.IsCompleted) await request;
            Assert.That(entered.Task.IsCompletedSuccessfully, Is.True);
            BootstrapSession replacement = fixture.Add(old);
            release.TrySetResult();
            (LightClientBootstrap? response, _) = await request;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Null);
                Assert.That(requested, Is.EqualTo(new[] { old.Peer }));
                Assert.That(fixture.Manager.GetBestPeers(0), Is.EquivalentTo(new[] { replacement.Peer, available.Peer }));
            }
            await old.Session.DidNotReceive().DisconnectAsync();
            await replacement.Session.DidNotReceive().DisconnectAsync();
            Assert.That(fixture.Manager.GetPeerDiagnostics(), Is.Empty);
        }
        finally
        {
            release.TrySetResult();
            await requestStop.CancelAsync();
            try { await request; }
            catch (OperationCanceledException) when (requestStop.IsCancellationRequested) { }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Optional_absence_on_other_production_cursors_does_not_recycle(
        [Values("_updateRequests", "_finalityRequests", "_optimisticRequests")] string cursor, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession unavailable = fixture.Add();
        BeaconPeerTransport.PeerRequests requests = fixture.Requests(cursor);
        Task attempt = cursor switch
        {
            "_updateRequests" => Reject<LightClientUpdate>(),
            "_finalityRequests" => Reject<LightClientFinalityUpdate>(),
            _ => Reject<LightClientOptimisticUpdate>(),
        };
        await attempt;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Manager.PeerCount, Is.EqualTo(1));
            Assert.That(BootstrapAbsenceFixture.Failures(unavailable.Peer), Is.Zero);
            Assert.That(fixture.Manager.GetPeerDiagnostics(), Is.Empty);
        }
        await unavailable.Session.DidNotReceive().DisconnectAsync();

        async Task Reject<T>() where T : class
        {
            (T? response, _) = await requests.RequestAsync<T>([unavailable.Peer],
                static (_, _) => Task.FromException<T>(BootstrapUnavailable()),
                static (_, _) => Task.FromResult(true), token);
            Assert.That(response, Is.Null);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_nonabsence_failure_does_not_invoke_normal_recycling(
        [Values] bool invalidProof, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession invalid = fixture.Add();
        BootstrapSession available = fixture.Add();
        LightClientBootstrap corrupted = ConsensusTests.Bootstrap(1, 1);
        corrupted.CurrentSyncCommitteeBranch![0] = Keccak.Compute("invalid bootstrap committee proof");
        List<IBeaconSyncPeer> requested = [];

        (LightClientBootstrap? response, _) = await fixture.RequestAsync([invalid.Peer, available.Peer], (peer, _) =>
        {
            requested.Add(peer);
            return !ReferenceEquals(peer, invalid.Peer) ? Task.FromResult(fixture.Bootstrap)
                : invalidProof ? Task.FromResult(corrupted)
                : Task.FromException<LightClientBootstrap>(new Eth2ReqRespException("Invalid request.", ReqRespFraming.ResponseCode.InvalidRequest));
        }, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Is.SameAs(fixture.Bootstrap));
            Assert.That(requested, Is.EqualTo(new[] { invalid.Peer, available.Peer }));
            Assert.That(fixture.Manager.PeerCount, Is.EqualTo(2));
            Assert.That(BootstrapAbsenceFixture.Failures(invalid.Peer), Is.EqualTo(1));
            Assert.That(BootstrapAbsenceFixture.ViolatedProtocol(invalid.Peer), Is.EqualTo(invalidProof));
        }
        await invalid.Session.DidNotReceive().DisconnectAsync();
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_absence_cancellation_precedes_normal_recycling(
        [Values] bool alreadyCanceled, CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession unavailable = fixture.Add();
        BootstrapSession available = fixture.Add();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (alreadyCanceled) await requestStop.CancelAsync();
        List<IBeaconSyncPeer> requested = [];
        Task<(LightClientBootstrap? Response, bool SawInapplicable)> request = fixture.RequestAsync([unavailable.Peer, available.Peer], async (peer, _) =>
        {
            requested.Add(peer);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await requestStop.CancelAsync();
            throw BootstrapUnavailable();
        }, requestStop.Token);
        try
        {
            if (!alreadyCanceled)
            {
                await Task.WhenAny(entered.Task, request).WaitAsync(token);
                if (request.IsCompleted) await request;
                Assert.That(entered.Task.IsCompletedSuccessfully, Is.True);
                release.TrySetResult();
            }
            Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
            IBeaconSyncPeer[] expected = alreadyCanceled ? [] : [unavailable.Peer, available.Peer];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requested, Is.EqualTo(expected));
                Assert.That(fixture.Manager.PeerCount, Is.EqualTo(2));
                Assert.That(BootstrapAbsenceFixture.Failures(unavailable.Peer), Is.Zero);
                Assert.That(BootstrapAbsenceFixture.Failures(available.Peer), Is.Zero);
                Assert.That(fixture.Manager.GetPeerDiagnostics(), Is.Empty);
            }
            await unavailable.Session.DidNotReceive().DisconnectAsync();
            await available.Session.DidNotReceive().DisconnectAsync();
        }
        finally
        {
            release.TrySetResult();
            await requestStop.CancelAsync();
            try { await request; }
            catch (OperationCanceledException) when (requestStop.IsCancellationRequested) { }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_absence_joins_current_session_cleanup_when_its_owner_cancels(CancellationToken token)
    {
        await using BootstrapAbsenceFixture fixture = new();
        BootstrapSession unavailable = fixture.Add();
        BootstrapSession available = fixture.Add();
        TaskCompletionSource cleanupEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        unavailable.Session.DisconnectAsync().Returns(_ => HoldCleanupAsync());
        using CancellationTokenSource requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        List<IBeaconSyncPeer> requested = [];
        Task<(LightClientBootstrap? Response, bool SawInapplicable)> request = fixture.RequestAsync([unavailable.Peer, available.Peer], (peer, _) =>
        {
            requested.Add(peer);
            return Task.FromException<LightClientBootstrap>(BootstrapUnavailable());
        }, requestStop.Token);
        try
        {
            await Task.WhenAny(cleanupEntered.Task, request).WaitAsync(token);
            if (request.IsCompleted) await request;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cleanupEntered.Task.IsCompletedSuccessfully, Is.True, "the constructor-wired callback must enter actual session cleanup");
                Assert.That(fixture.Manager.PeerCount, Is.EqualTo(1), "capacity is released before slow disconnect completion");
            }
            await requestStop.CancelAsync();
            Assert.That(request.IsCompleted, Is.False, "the request owner must still join its current cleanup");
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await requestStop.CancelAsync();
            try { await request; }
            catch (OperationCanceledException) when (requestStop.IsCancellationRequested) { }
        }
        PeerManager.PeerDiagnostics diagnostic = fixture.Manager.GetPeerDiagnostics().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requested, Is.EqualTo(new[] { unavailable.Peer }));
            Assert.That(BootstrapAbsenceFixture.Failures(unavailable.Peer), Is.Zero);
            Assert.That(diagnostic.Banned, Is.False);
        }
        await unavailable.Session.Received(1).DisconnectAsync();
        await available.Session.DidNotReceive().DisconnectAsync();

        async Task HoldCleanupAsync()
        {
            cleanupEntered.TrySetResult();
            await releaseCleanup.Task.WaitAsync(token);
        }
    }

    private static Exception BootstrapUnavailable(bool wrapped = false)
    {
        Exception failure = new Eth2ReqRespException("Optional bootstrap unavailable.", ReqRespFraming.ResponseCode.ResourceUnavailable);
        return wrapped ? new AggregateException(failure) : failure;
    }

    private sealed record BootstrapSession(IBeaconSyncPeer Peer, ISession Session, PeerId Remote);

    private sealed class BootstrapAbsenceFixture : IAsyncDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly MemColumnsDb<BeaconChainDbColumns> _db = new();
        private readonly BeaconPeerTransport _transport;
        internal ManualDeadlineClock Clock { get; } = new();
        internal PeerManager Manager { get; }
        internal BeaconPeerTransport.PeerProviders Providers { get; }
        internal LightClientBootstrap Bootstrap { get; } = ConsensusTests.Bootstrap(1, 1);

        internal BootstrapAbsenceFixture()
        {
            Clock.SetSlot(14);
            _transport = new(ConsensusTests.Spec, LimboLogs.Instance, _db, new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance), time: Clock, quicPort: 0);
            Manager = (PeerManager)typeof(BeaconPeerTransport).GetField("_peers", Flags)!.GetValue(_transport)!;
            Providers = (BeaconPeerTransport.PeerProviders)typeof(BeaconPeerTransport).GetField("_providers", Flags)!.GetValue(_transport)!;
        }

        internal BootstrapSession Add(BootstrapSession? replacing = null)
        {
            PeerId remote = replacing?.Remote ?? new Identity().PeerId;
            string address = replacing?.Peer.Id ?? $"/ip4/127.0.0.1/tcp/9000/p2p/{remote}";
            ISession session = Substitute.For<ISession>();
            IBeaconSyncPeer peer = (IBeaconSyncPeer)typeof(PeerManager).GetMethod("AddPeerForTest", Flags)!
                .Invoke(Manager, [session, address, new StatusMessageV2 { HeadSlot = 14 }, true])!;
            Providers.Admit(peer, PeerDirection.Outbound);
            return new(peer, session, remote);
        }

        internal BeaconPeerTransport.PeerRequests Requests(string field) =>
            (BeaconPeerTransport.PeerRequests)typeof(BeaconPeerTransport).GetField(field, Flags)!.GetValue(_transport)!;

        internal void NotifyPeerAdmitted(IBeaconSyncPeer peer) =>
            ((Action<IBeaconSyncPeer>)typeof(PeerManager).GetField(nameof(PeerManager.PeerAdmitted), Flags)!.GetValue(Manager)!).Invoke(peer);

        internal Task<LightClientBootstrap> BootstrapAsync(CancellationToken token) =>
            _transport.BootstrapAsync(SszRoots.HashTreeRoot(Bootstrap.Header!.Beacon!), (value, _) =>
            {
                ValidateBootstrap(value);
                return Task.CompletedTask;
            }, token);

        internal Task<LightClientUpdate> UpdateAsync(ulong period, Func<LightClientUpdate, CancellationToken, Task> validate, CancellationToken token) =>
            _transport.UpdateAsync(period, validate, token);

        internal Task<(LightClientBootstrap? Response, bool SawInapplicable)> RequestAsync(
            IReadOnlyList<IBeaconSyncPeer> peers, Func<IBeaconSyncPeer, CancellationToken, Task<LightClientBootstrap>> request, CancellationToken token) =>
            Requests("_bootstrapRequests").RequestAsync(peers, request, Validate<LightClientBootstrap>(ValidateBootstrap), token);

        private void ValidateBootstrap(LightClientBootstrap bootstrap) => _ = new LightClientStore(ConsensusTests.Spec,
            SszRoots.HashTreeRoot(Bootstrap.Header!.Beacon!), bootstrap,
            ConsensusTests.Spec.GetSlotAtTime((ulong)Clock.GetUtcNow().ToUnixTimeSeconds()));

        internal void RecordCredit(BootstrapSession source, string credit)
        {
            if (credit == "bootstrap")
            {
                ValidateBootstrap(Bootstrap);
                Providers.RecordValidated(source.Peer, Bootstrap);
                return;
            }
            LightClientUpdate update = ConsensusTests.Update(1, 11, 12, 1);
            LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(Bootstrap.Header!.Beacon!), Bootstrap, 14);
            store.Process(update, 14);
            if (credit == "gossip") Providers.RecordGossip(source.Remote, update.AttestedHeader!.Beacon!.Slot);
            else Providers.RecordValidated(source.Peer, update);
        }

        internal static long Failures(IBeaconSyncPeer peer) => (long)typeof(PeerManager)
            .GetMethod("FailuresReportedForTest", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [peer])!;

        internal static bool ViolatedProtocol(IBeaconSyncPeer peer) => (bool)peer.GetType()
            .GetProperty("ViolatedProtocolSinceLastHealthyCheck", Flags | BindingFlags.Public)!.GetValue(peer)!;

        internal bool CanDial(string address)
        {
            object history = typeof(PeerManager).GetField("_dialHistory", Flags)!.GetValue(Manager)!;
            return (bool)history.GetType().GetMethod("CanDial", Flags)!.Invoke(history, [address])!;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _transport.DisposeAsync(); }
            finally { _db.Dispose(); }
        }
    }


    private static ReadOnlySpan<byte> HintKey => "light-client-supplier-hints/v1"u8;

    private static BootstrapPeer HintPeer(bool quic = false) => new(ConsensusTests.Bootstrap(1, 1),
        $"/ip4/127.0.0.1/{(quic ? "udp/9000/quic-v1" : "tcp/9000")}/p2p/{new Identity().PeerId}");

    private static BeaconPeerTransport.PeerProviders LearnHints(IDb db, ManualDeadlineClock clock, params BootstrapPeer[] peers)
    {
        BeaconPeerTransport.PeerProviders providers = new(ConsensusTests.Spec, clock, metadata: db);
        foreach (BootstrapPeer peer in peers)
        {
            providers.Admit(peer, PeerDirection.Outbound);
            providers.RecordValidated(peer, ConsensusTests.Bootstrap(1, 1));
        }
        return providers;
    }

    private sealed class HintDb : MemDb
    {
        internal bool Fail;
        internal bool FailRead;
        internal Action? BeforeSave;
        internal int Attempts;

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (FailRead && key.SequenceEqual(HintKey)) throw new IOException("Injected optional hint read failure.");
            return base.Get(key, flags);
        }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (key.SequenceEqual(HintKey))
            {
                Attempts++;
                BeforeSave?.Invoke();
                if (Fail) throw new IOException("Injected optional hint write failure.");
            }
            base.Set(key, value, flags);
        }
    }

    private static BootstrapPeer[] ProviderPeers(int count, string first = "first") => Enumerable.Range(0, count)
        .Select(index => new BootstrapPeer(ConsensusTests.Bootstrap(1, 1), $"/ip4/127.0.0.1/tcp/9000/p2p/{(index == 0 ? first : index.ToString())}")).ToArray();

    private static PeerRecord[] Connected(IEnumerable<BootstrapPeer> peers) => peers.Select(peer => new PeerRecord(
        peer.Id[(peer.Id.LastIndexOf("/p2p/", StringComparison.Ordinal) + 5)..], PeerDirection.Outbound,
        PeerConnectionState.Connected, peer.Id, null, null)).ToArray();

    private static Func<T, CancellationToken, Task<bool>> Validate<T>(Action<T> validate) => (value, _) =>
    {
        validate(value);
        return Task.FromResult(true);
    };

    private static Task<bool> AdvanceOptimistic(LightClientStore store, LightClientOptimisticUpdate update)
    {
        ulong before = store.OptimisticHeader.Beacon!.Slot;
        store.Process(update, 14);
        return Task.FromResult(store.OptimisticHeader.Beacon!.Slot > before);
    }

    private static LightClientStore OptimisticStore(LightClientBootstrap bootstrap)
    {
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 12);
        store.Process(Optimistic(10), 12);
        return store;
    }

    private static LightClientOptimisticUpdate Optimistic(ulong slot, int participants = 342, byte key = 1)
    {
        LightClientUpdate signed = ConsensusTests.Update(1, slot, slot + 1, key, participants);
        return new()
        {
            AttestedHeader = signed.AttestedHeader,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        };
    }

    private sealed class BootstrapPeer(LightClientBootstrap bootstrap, string id = "light-client-test") : IBeaconSyncPeer
    {
        public List<PeerFailureReason> Failures { get; } = [];
        public string Id => id;
        public ulong HeadSlot => 1;
        public PeerColumnCustody Custody => default!;
        public IReadOnlyList<string>? AdvertisedProtocols { get; init; }

        public Task<LightClientBootstrap> RequestLightClientBootstrapAsync(Hash256 root, CancellationToken token) =>
            Task.FromResult(bootstrap);

        public void ReportFailure(PeerFailureReason reason, string? detail = null) => Failures.Add(reason);

        public Task<IReadOnlyList<ForkedSignedBeaconBlock>> RequestBlocksByRangeAsync(ulong startSlot, ulong count,
            CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<ForkedSignedBeaconBlock>> RequestBlocksByRootAsync(Hash256[] roots,
            CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<DataColumnSidecar>> RequestDataColumnSidecarsByRangeAsync(ulong startSlot, ulong count,
            ulong[] columns, CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<DataColumnSidecar>> RequestDataColumnSidecarsByRootAsync(
            DataColumnsByRootIdentifier[] identifiers, CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<DataColumnSidecarGloas>> RequestGloasDataColumnSidecarsByRangeAsync(ulong startSlot,
            ulong count, ulong[] columns, CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<DataColumnSidecarGloas>> RequestGloasDataColumnSidecarsByRootAsync(
            DataColumnsByRootIdentifier[] identifiers, CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<SignedExecutionPayloadEnvelope>> RequestExecutionPayloadEnvelopesByRangeAsync(
            ulong startSlot, ulong count, CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyList<SignedExecutionPayloadEnvelope>> RequestExecutionPayloadEnvelopesByRootAsync(
            Hash256[] roots, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class ManualDeadlineClock : TimeProvider
    {
        private DateTimeOffset _now;
        private long _timestamp;
        private TimerCallback? _callback;
        private object? _state;

        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void SetSlot(ulong slot)
        {
            DateTimeOffset next = DateTimeOffset.FromUnixTimeSeconds((long)(ConsensusTests.Spec.GenesisTime + slot * ConsensusTests.Spec.SecondsPerSlot));
            Advance(next - _now);
        }
        internal void Advance(TimeSpan elapsed) { _now += elapsed; _timestamp += elapsed.Ticks; }
        internal void MoveUtc(TimeSpan elapsed) => _now += elapsed;
        internal void ResetTimestamp() => _timestamp = 0;

        public TimeSpan DueTime { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            return new NoopTimer();
        }

        public void Expire() => _callback!(_state);

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }
}
