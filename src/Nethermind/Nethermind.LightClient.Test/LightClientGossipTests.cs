// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Threading.Channels;
using Google.Protobuf;
using Multiformats.Address.Net;
using Multiformats.Address.Protocols;
using Nethermind.BeaconChain;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.LightClient.Consensus;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;
using Nethermind.Logging;
using NSubstitute;
using Snappier;

namespace Nethermind.LightClient.Test;

public class LightClientGossipTests
{
    [Test]
    [CancelAfter(120_000)]
    public async Task Distinct_anonymous_light_client_updates_authenticate_over_one_libp2p_connection([Values] bool quic, CancellationToken token)
    {
        if (quic && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            Assert.That(QuicListener.IsSupported && QuicConnection.IsSupported, Is.True, "Windows CI must exercise QUIC with the bundled MsQuic runtime.");
        if (quic && (!QuicListener.IsSupported || !QuicConnection.IsSupported)) Assert.Ignore("MsQuic is unavailable on this runner.");
        ManualClock clock = new();
        clock.SetSlot(10, 6);
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 10);
        await using LightClientGossip gossip = new(ConsensusTests.Spec, LimboLogs.Instance, clock);
        PubsubRouter senderRouter = null!, receiverRouter = null!;
        PubsubSettings senderSettings = null!, receiverSettings = null!;
        await using BeaconP2P sender = CreateHost(quic: quic, configure: (router, settings) =>
        {
            senderRouter = router;
            senderSettings = settings;
        });
        await using BeaconP2P receiver = CreateHost(gossip, quic, (router, settings) =>
        {
            receiverRouter = router;
            receiverSettings = settings;
        });
        await sender.StartAsync(token);
        await receiver.StartAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(senderSettings.DefaultSignaturePolicy, Is.EqualTo(PubsubSettings.SignaturePolicy.StrictNoSign));
            Assert.That(receiverSettings.DefaultSignaturePolicy, Is.EqualTo(PubsubSettings.SignaturePolicy.StrictNoSign));
        }
        Channel<(PeerId Source, Message Message)> receivedWire = System.Threading.Channels.Channel.CreateUnbounded<(PeerId, Message)>();
        Func<PeerId, Message, MessageValidity> verify = receiverRouter.VerifyMessage!;
        receiverRouter.VerifyMessage = (source, message) =>
        {
            receivedWire.Writer.TryWrite((source, message.Clone()));
            return verify(source, message);
        };
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<ulong> optimisticReceived = System.Threading.Channels.Channel.CreateUnbounded<ulong>();
        gossip.Start(receiver.GetTopic, (update, _) =>
        {
            ulong before = store.FinalizedHeader.Beacon!.Slot;
            store.Process(update, ConsensusTests.Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds()));
            received.TrySetResult();
            return Task.FromResult(store.FinalizedHeader.Beacon!.Slot > before);
        }, (update, _) =>
        {
            ulong before = store.OptimisticHeader.Beacon!.Slot;
            store.Process(update, ConsensusTests.Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds()));
            optimisticReceived.Writer.TryWrite(update.AttestedHeader!.Beacon!.Slot);
            return Task.FromResult(store.OptimisticHeader.Beacon!.Slot > before);
        }, token);
        byte[] digest = ForkDigest.Compute(ConsensusTests.Spec, 0);
        string finalityTopic = GossipTopics.Topic(digest, GossipTopics.LightClientFinalityUpdate);
        string optimisticTopic = GossipTopics.Topic(digest, GossipTopics.LightClientOptimisticUpdate);
        ITopic finalityPublisher = sender.GetTopic(finalityTopic);
        ITopic optimisticPublisher = sender.GetTopic(optimisticTopic);
        int senderQuicPort = quic ? ListenPort(sender, quic) : 0;
        BeaconChainConfig managerConfig = new() { P2PPort = 0, QuicPort = senderQuicPort };
        BeaconChainStore managerStore = new(new MemColumnsDb<BeaconChainDbColumns>(), ConsensusTests.Spec);
        BeaconDiscovery discovery = new(managerConfig, ConsensusTests.Spec, managerStore, Substitute.For<Nethermind.Network.IIPResolver>(), Timestamper.Default, LimboLogs.Instance,
            new Nethermind.Network.NetworkStorage(new MemDb(), LimboLogs.Instance));
        PeerManager manager = new(sender, managerConfig, new BeaconChainStatusHolder(ConsensusTests.Spec, Timestamper.Default), LimboLogs.Instance,
            discovery, Timestamper.Default, managerStore, ConsensusTests.Spec);
        int port = ListenPort(receiver, quic);
        string transport = quic ? $"udp/{port}/quic-v1" : $"tcp/{port}";
        bool connected = await manager.TryAddPeerAsync($"/ip4/127.0.0.1/{transport}/p2p/{receiver.LocalPeerId}", token);
        Assert.That(connected, Is.True);
        bool established = sender.TryGetEstablishedSession(receiver.LocalPeerId!, out ISession? originalSession);
        Assert.That(established, Is.True);
        while (!HasMeshPeer(senderRouter, finalityTopic, receiver.LocalPeerId!) || !HasMeshPeer(senderRouter, optimisticTopic, receiver.LocalPeerId!) ||
            !HasMeshPeer(receiverRouter, finalityTopic, sender.LocalPeerId!) || !HasMeshPeer(receiverRouter, optimisticTopic, sender.LocalPeerId!))
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        finalityPublisher.Publish(Snappy.CompressToArray(LightClientWireCodec.EncodeFinality(Finality(ConsensusTests.Update(2, 3, 4, 1)), ConsensusTests.Spec)));
        await received.Task.WaitAsync(token);
        (PeerId Source, Message Message) finalityWire = await receivedWire.Reader.ReadAsync(token);
        Assert.That(finalityWire.Message.Topic, Is.EqualTo(finalityTopic));
        List<Message> optimisticWire = [];
        foreach (ulong slot in new[] { 4UL, 5UL })
        {
            optimisticPublisher.Publish(Snappy.CompressToArray(LightClientWireCodec.EncodeOptimistic(Optimistic(ConsensusTests.Update(2, slot, slot + 1, 1)), ConsensusTests.Spec)));
            Assert.That(await optimisticReceived.Reader.ReadAsync(token), Is.EqualTo(slot));
            (PeerId Source, Message Message) wire = await receivedWire.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(wire.Source, Is.EqualTo(sender.LocalPeerId));
                Assert.That(wire.Message.Topic, Is.EqualTo(optimisticTopic));
            }
            optimisticWire.Add(wire.Message);
        }
        Assert.That(sender.TryGetEstablishedSession(receiver.LocalPeerId!, out ISession? currentSession), Is.True);
        using (Assert.EnterMultipleScope())
        {
            foreach (Message wire in optimisticWire.Prepend(finalityWire.Message))
                Assert.That(wire.HasFrom || wire.HasSeqno || wire.HasSignature || wire.HasKey, Is.False, "eth2 gossip omits every authorship field");
            Assert.That(receiverSettings.GetMessageId(optimisticWire[0]), Is.Not.EqualTo(receiverSettings.GetMessageId(optimisticWire[1])));
            Assert.That(currentSession, Is.SameAs(originalSession));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(5));
        }
    }

    private static bool HasMeshPeer(PubsubRouter router, string topic, PeerId peer)
    {
        lock (router)
            return ((IRoutingStateContainer)router).Mesh.TryGetValue(topic, out HashSet<PeerId>? peers) && peers.Contains(peer);
    }

    private static int ListenPort(BeaconP2P host, bool quic) =>
        host.ListenAddresses.Single(address => quic ? address.Has<QUICv1>() : address.Has<TCP>()).ToEndPoint().Port;

    private static BeaconP2P CreateHost(LightClientGossip? gossip = null, bool quic = false,
        Action<PubsubRouter, PubsubSettings>? configure = null) => new(new BeaconChainConfig { P2PPort = 0, QuicPort = quic ? FreeUdpPort() : 0 },
        ConsensusTests.Spec, new BeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>(), ConsensusTests.Spec),
        new BeaconChainStatusHolder(ConsensusTests.Spec, Timestamper.Default), new LocalMetadataSource(new BeaconChainConfig(), new BeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>(), ConsensusTests.Spec)),
        new DataColumnSidecarPool(new MemoryOnlyDataColumnSidecars(new BeaconChainConfig()), new BeaconChainConfig()),
        new MemoryExecutionPayloadEnvelopePool(new BeaconChainConfig()), LimboLogs.Instance,
        new SlotClock(ConsensusTests.Spec, Timestamper.Default), AdmitAllInboundPeers.Instance,
        new DelegateGossipConfigurer((router, settings) =>
        {
            gossip?.Configure(router, settings, CancellationToken.None);
            configure?.Invoke(router, settings);
        }));

    private static int FreeUdpPort()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private sealed class DelegateGossipConfigurer(Action<PubsubRouter, PubsubSettings> configure) : IGossipRouterConfigurer
    {
        public void Configure(PubsubRouter router, PubsubSettings settings, CancellationToken token) => configure(router, settings);

        public ITopic GetTopic(PubsubRouter router, string topicId) => router.GetTopic(topicId);
    }

    [Test]
    public async Task Finality_then_matching_optimistic_are_authenticated_and_forwarded_once()
    {
        await using Fixture fixture = new();
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1);
        LightClientFinalityUpdate finality = Finality(update);
        LightClientOptimisticUpdate optimistic = Optimistic(update);

        MessageValidity first = await fixture.Handle(finality);
        MessageValidity second = await fixture.Handle(optimistic);
        MessageValidity duplicate = await fixture.Handle(optimistic);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(first, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(second, Is.EqualTo(MessageValidity.Accepted));
        Assert.That(duplicate, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(fixture.Store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
        Assert.That(fixture.Store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
    }

    [Test]
    public async Task Invalid_signature_is_rejected_without_advancing_the_store()
    {
        await using Fixture fixture = new();
        PeerId source = new Identity().PeerId;
        List<ulong> authenticated = [];
        fixture.Gossip.ValidatedUpdate = (_, slot) => authenticated.Add(slot);
        LightClientOptimisticUpdate update = Optimistic(ConsensusTests.Update(2, 3, 4, 1));
        update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(new byte[96]);

        MessageValidity validity = await fixture.Handle(update, source);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
            Assert.That(fixture.Store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(authenticated, Is.Empty);
        }
    }

    [Test]
    public async Task Authenticated_gossip_identifies_its_supplier_even_when_the_head_is_already_known([Values] bool finality)
    {
        await using Fixture fixture = new();
        PeerId source = new Identity().PeerId;
        List<(PeerId Source, ulong Slot)> authenticated = [];
        fixture.Gossip.ValidatedUpdate = (peer, slot) => authenticated.Add((peer, slot));
        LightClientUpdate update = ConsensusTests.Update(2, 3, 4, 1);

        for (int i = 0; i < 2; i++)
        {
            MessageValidity result = finality ? await fixture.Handle(Finality(update), source) : await fixture.Handle(Optimistic(update), source);
            Assert.That(result, Is.EqualTo(i == 0 ? MessageValidity.Accepted : MessageValidity.Ignored));
        }

        Assert.That(authenticated, Is.EqualTo(new[] { (source, 3UL), (source, 3UL) }));
    }

    [Test]
    public async Task Gossip_rejected_by_local_consensus_state_does_not_credit_a_supplier([Values] bool unavailableCommittee)
    {
        ManualClock clock = new();
        clock.SetSlot(10, 6);
        await using LightClientGossip gossip = new(ConsensusTests.Spec, LimboLogs.Instance, clock);
        List<ulong> authenticated = [];
        gossip.ValidatedUpdate = (_, slot) => authenticated.Add(slot);
        gossip.Start(static _ => new FakeTopic(), static (_, _) => Task.FromResult(false), (_, _) =>
            Task.FromException<bool>(unavailableCommittee ? new LightClientLocalStateException("Committee unavailable.")
                : new IrrelevantLightClientUpdateException()), CancellationToken.None);
        string topic = GossipTopics.Topic(ForkDigest.Compute(ConsensusTests.Spec, 0), GossipTopics.LightClientOptimisticUpdate);

        await gossip.HandleAsync(topic, Snappy.CompressToArray(LightClientWireCodec.EncodeOptimistic(
            Optimistic(ConsensusTests.Update(2, 3, 4, 1)), ConsensusTests.Spec)), static _ => true,
            CancellationToken.None, new Identity().PeerId);

        Assert.That(authenticated, Is.Empty);
    }

    [Test]
    public async Task Early_message_is_ignored_only_after_authentication([Values] bool valid)
    {
        await using Fixture fixture = new();
        LightClientOptimisticUpdate update = Optimistic(ConsensusTests.Update(2, 3, 4, 1));
        fixture.Clock.SetSlot(4, 0);
        if (!valid) update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(new byte[96]);

        MessageValidity validity = await fixture.Handle(update);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validity, Is.EqualTo(valid ? MessageValidity.Ignored : MessageValidity.Rejected));
            Assert.That(fixture.Store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(valid ? 3 : 1));
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Next_slot_gossip_can_advance_locally_after_waiting_without_forwarding_early_data([Values] bool finality, CancellationToken token)
    {
        ConsensusTests.RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds(
            (long)(ConsensusTests.Spec.GenesisTime + 3 * ConsensusTests.Spec.SecondsPerSlot + 6)));
        LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
        LightClientStore store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 3);
        await using LightClientGossip gossip = new(ConsensusTests.Spec, LimboLogs.Instance, clock);
        List<ulong> credited = [];
        int attempts = 0;
        gossip.ValidatedUpdate = (_, slot) => credited.Add(slot);
        gossip.Start(static _ => new FakeTopic(), (update, stopping) => ProcessAsync(() => store.Process(update, CurrentSlot()), stopping),
            (update, stopping) => ProcessAsync(() => store.Process(update, CurrentSlot()), stopping), token);
        LightClientUpdate signed = ConsensusTests.Update(2, 3, 4, 1);
        string topic = GossipTopics.Topic(ForkDigest.Compute(ConsensusTests.Spec, 0),
            finality ? GossipTopics.LightClientFinalityUpdate : GossipTopics.LightClientOptimisticUpdate);
        byte[] ssz = finality ? LightClientWireCodec.EncodeFinality(Finality(signed), ConsensusTests.Spec)
            : LightClientWireCodec.EncodeOptimistic(Optimistic(signed), ConsensusTests.Spec);

        Task<MessageValidity> pending = gossip.HandleAsync(topic, Snappy.CompressToArray(ssz), static _ => true,
            token, new Nethermind.Libp2p.Core.Identity().PeerId);
        await clock.WaitForTimersAsync(2).WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(credited, Is.Empty);
        }
        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.That(await pending.WaitAsync(token), Is.EqualTo(MessageValidity.Ignored));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(finality ? 2 : 1));
            Assert.That(credited, Is.EqualTo(new[] { 3UL }));
        }

        ulong CurrentSlot() => ConsensusTests.Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds());
        Task<bool> ProcessAsync(Action process, CancellationToken stopping) =>
            ConsensusSync.ProcessWithTimeRetryAsync(ConsensusTests.Spec, clock, () =>
            {
                attempts++;
                process();
                return Task.FromResult(true);
            }, stopping);
    }

    [Test]
    public async Task Wrong_fork_digest_is_rejected_without_processing()
    {
        await using Fixture fixture = new();
        LightClientOptimisticUpdate update = Optimistic(ConsensusTests.Update(2, 3, 4, 1));
        string wrong = GossipTopics.Topic(ForkDigest.Compute(ConsensusTests.Spec, 1), GossipTopics.LightClientOptimisticUpdate);

        MessageValidity validity = await fixture.Gossip.HandleAsync(wrong,
            Snappy.CompressToArray(LightClientWireCodec.EncodeOptimistic(update, ConsensusTests.Spec)), static _ => true, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
            Assert.That(fixture.Store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Malformed_and_oversized_payloads_are_rejected([Values] bool oversized)
    {
        await using Fixture fixture = new();
        byte[] payload = oversized ? new byte[LightClientGossip.MaxUpdateBytes + 1] : [0, 1, 2];
        MessageValidity validity = await fixture.Gossip.HandleAsync(fixture.Topic(GossipTopics.LightClientOptimisticUpdate),
            Snappy.CompressToArray(payload), static _ => true, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validity, Is.EqualTo(MessageValidity.Rejected));
            Assert.That(fixture.Store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Topics_rotate_before_fork_and_retire_two_epochs_afterwards()
    {
        await using Fixture fixture = new();
        string old = fixture.Topic(GossipTopics.LightClientOptimisticUpdate);
        string next = GossipTopics.Topic(ForkDigest.Compute(ConsensusTests.Spec, 1), GossipTopics.LightClientOptimisticUpdate);
        Assert.That(fixture.Topics.ContainsKey(next), Is.True);
        fixture.Clock.SetSlot(96, 6);
        fixture.Gossip.RefreshTopics(fixture.GetTopic);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Topics[old].UnsubscribeCount, Is.EqualTo(1));
            Assert.That(fixture.Gossip.Verify(null!, new Message { Topic = old, Data = ByteString.Empty }), Is.EqualTo(MessageValidity.Throttled));
            Assert.That(fixture.Gossip.Verify(null!, new Message { Topic = next, Data = ByteString.Empty }), Is.EqualTo(MessageValidity.Deferred));
        }
    }

    [TestCase(31ul, 3498, false)]
    [TestCase(31ul, 3499, true)]
    [TestCase(32ul, 2499, false)]
    [TestCase(32ul, 2500, true)]
    [TestCase(33ul, 2499, false)]
    [TestCase(33ul, 2500, true)]
    public async Task Due_time_includes_the_gossip_clock_allowance(ulong signatureSlot, int milliseconds, bool expected)
    {
        ManualClock clock = new();
        clock.SetSlot(signatureSlot, 0, milliseconds);
        await using LightClientGossip gossip = new(ConsensusTests.Spec with { GloasForkEpoch = 1 }, LimboLogs.Instance, clock);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gossip.IsDue(signatureSlot), Is.EqualTo(expected));
            Assert.That(gossip.IsDue(ulong.MaxValue), Is.False);
        }
    }

    private static LightClientFinalityUpdate Finality(LightClientUpdate update) => new()
    {
        AttestedHeader = update.AttestedHeader,
        FinalizedHeader = update.FinalizedHeader,
        FinalityBranch = update.FinalityBranch,
        SyncAggregate = update.SyncAggregate,
        SignatureSlot = update.SignatureSlot,
    };

    private static LightClientOptimisticUpdate Optimistic(LightClientUpdate update) => new()
    {
        AttestedHeader = update.AttestedHeader,
        SyncAggregate = update.SyncAggregate,
        SignatureSlot = update.SignatureSlot,
    };

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly ManualClock Clock = new();
        internal readonly LightClientGossip Gossip;
        internal readonly LightClientStore Store;
        internal readonly Dictionary<string, FakeTopic> Topics = [with(StringComparer.Ordinal)];

        internal Fixture()
        {
            Clock.SetSlot(10, 6);
            LightClientBootstrap bootstrap = ConsensusTests.Bootstrap(1, 1);
            Store = new(ConsensusTests.Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 10);
            Gossip = new(ConsensusTests.Spec, LimboLogs.Instance, Clock);
            Gossip.Start(GetTopic, (update, _) =>
            {
                ulong before = Store.FinalizedHeader.Beacon!.Slot;
                Store.Process(update, Slot());
                return Task.FromResult(Store.FinalizedHeader.Beacon!.Slot > before);
            }, (update, _) =>
            {
                ulong before = Store.OptimisticHeader.Beacon!.Slot;
                Store.Process(update, Slot());
                return Task.FromResult(Store.OptimisticHeader.Beacon!.Slot > before);
            }, CancellationToken.None);
        }

        internal ITopic GetTopic(string name)
        {
            if (!Topics.TryGetValue(name, out FakeTopic? topic)) Topics[name] = topic = new();
            return topic;
        }

        private ulong Slot() => ConsensusTests.Spec.GetSlotAtTime((ulong)Clock.GetUtcNow().ToUnixTimeSeconds());
        internal string Topic(string name) => GossipTopics.Topic(ForkDigest.Compute(ConsensusTests.Spec, 0), name);
        internal Task<MessageValidity> Handle(LightClientFinalityUpdate update, PeerId? source = null) => Gossip.HandleAsync(Topic(GossipTopics.LightClientFinalityUpdate),
            Snappy.CompressToArray(LightClientWireCodec.EncodeFinality(update, ConsensusTests.Spec)), static _ => true, CancellationToken.None, source);
        internal Task<MessageValidity> Handle(LightClientOptimisticUpdate update, PeerId? source = null) => Gossip.HandleAsync(Topic(GossipTopics.LightClientOptimisticUpdate),
            Snappy.CompressToArray(LightClientWireCodec.EncodeOptimistic(update, ConsensusTests.Spec)), static _ => true, CancellationToken.None, source);
        public ValueTask DisposeAsync() => Gossip.DisposeAsync();
    }

    private sealed class FakeTopic : ITopic
    {
        public event Action<PeerId, byte[]>? OnMessage { add { } remove { } }
        public bool IsSubscribed { get; private set; }
        public bool HasHandlers => false;
        internal int UnsubscribeCount { get; private set; }
        public void Subscribe() => IsSubscribed = true;
        public void Unsubscribe() { IsSubscribed = false; UnsubscribeCount++; }
        public void Publish(byte[] value) { }
        public void Publish(IMessage value) { }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void SetSlot(ulong slot, int seconds, int milliseconds = 0) => _now = DateTimeOffset.FromUnixTimeSeconds(
            (long)(ConsensusTests.Spec.GenesisTime + slot * ConsensusTests.Spec.SecondsPerSlot)).AddSeconds(seconds).AddMilliseconds(milliseconds);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NoopTimer();
        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }
}
