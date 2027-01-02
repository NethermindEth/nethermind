// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Reflection;
using Autofac;
using Google.Protobuf;
using Multiformats.Address;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;
using Snappier;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

public partial class GossipRouterTests
{
    // A Fulu/BPO2-era mainnet slot so messages exercise the current digest configuration.
    private const ulong CurrentSlot = 13_410_304;

    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;

    [Test]
    public async Task Retiring_digest_sends_unsubscribe_and_skips_validation_without_caching([Values] bool column, [Values] bool getTopic)
    {
        using PubsubRouter pubsub = new(new PeerStore(), new PubsubSettings
        {
            DefaultSignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign,
            GetMessageId = static message => new MessageId(Eth2MessageId.Compute(message.Topic, message.Data.Span)),
        });
        int verified = 0;
        pubsub.VerifyMessage = (_, _) => { verified++; return MessageValidity.Ignored; };
        ForkDigest digest = ForkDigest.Compute(Spec, Spec.GetEpoch(CurrentSlot));
        GossipRouter gossip = CreateRouter(getTopic: topicId => pubsub.GetTopic(topicId));
        ColumnGossipRouter columns = new(Spec, new SlotClock(Spec, new ManualTimestamper(
            DateTime.UnixEpoch.AddSeconds(Spec.GenesisTime + CurrentSlot * Spec.SecondsPerSlot))), LimboLogs.Instance);
        if (column)
        {
            columns.Start(topicId => pubsub.GetTopic(topicId), digest, [0]);
        }
        else
        {
            gossip.SubscribeDigest(digest);
        }

        string topicId = GossipTopics.Topic(digest, column ? GossipTopics.DataColumnSidecarTopicName(0) : GossipTopics.BeaconBlock);
        ITopic topic = pubsub.GetTopic(topicId);
        (PeerId peer, List<Rpc> sent, Func<Rpc, Task> receive) = await ConnectSubscribedPeer(pubsub, topicId);
        ((IRoutingStateContainer)pubsub).Mesh[topicId].Add(peer);
        sent.Clear();

        if (column)
        {
            columns.UnsubscribeDigest(digest);
        }
        else
        {
            gossip.UnsubscribeDigest(digest);
        }

        Rpc publish = new();
        publish.Publish.Add(new Message { Topic = topicId, Data = ByteString.CopyFrom([1]) });
        await receive(publish);
        await receive(publish);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topic.IsSubscribed, Is.False);
            Assert.That(sent.SelectMany(static rpc => rpc.Subscriptions).Any(s => s.Topicid == topicId && !s.Subscribe), Is.True);
            Assert.That(sent.SelectMany(static rpc => rpc.Control?.Prune ?? []).Any(p => p.TopicID == topicId), Is.True);
            Assert.That(verified, Is.Zero);
        }

        string kept = GossipTopics.Topic(ForkDigest.Compute(Spec, 0), GossipTopics.BeaconBlock);
        pubsub.GetTopic(kept);
        (_, List<Rpc> toLaterPeer, _) = await ConnectSubscribedPeer(pubsub, kept);
        string[] announced = [.. toLaterPeer.SelectMany(static rpc => rpc.Subscriptions).Where(static s => s.Subscribe).Select(static s => s.Topicid)];
        Assert.That(announced, Does.Contain(kept).And.Not.Contain(topicId), "a peer connecting after retirement is told only of subscribed topics");

        if (getTopic)
        {
            topic = pubsub.GetTopic(topicId);
        }
        else
        {
            topic.Subscribe();
        }

        Assert.That(topic.IsSubscribed, Is.True);
        await receive(publish);
        Assert.That(verified, Is.EqualTo(1), "retired messages do not enter the seen cache, and rejoining restores validation");
    }

    // Consumed gossip earns no mesh delivery credit; unanswered IWANTs cost behaviour penalties with the library defaults.
    [Test]
    [CancelAfter(30_000)]
    public async Task Mesh_peer_that_delivers_no_accepted_message_and_breaks_a_promise_stays_in_the_mesh(CancellationToken token)
    {
        using IContainer container = BeaconChainTestContainer.Builder().Build();
        await using BeaconP2P p2p = container.Resolve<BeaconP2P>();
        using PubsubRouter pubsub = new(new PeerStore(), p2p.PubsubSettingsForTest);
        int verified = 0;
        pubsub.VerifyMessage = (_, _) => { verified++; return MessageValidity.Ignored; };
        string topicId = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GetEpoch(CurrentSlot)), GossipTopics.BeaconBlock);
        pubsub.GetTopic(topicId);
        (PeerId peer, _, Func<Rpc, Task> receive) = await ConnectSubscribedPeer(pubsub, topicId);
        await pubsub.Heartbeat();
        Assert.That(((IRoutingStateContainer)pubsub).Mesh[topicId], Does.Contain(peer), "the heartbeat grafts the subscribed peer");
        Rpc ihave = new() { Control = new ControlMessage() };
        ihave.Control.Ihave.Add(new ControlIHave { TopicID = topicId, MessageIDs = { ByteString.CopyFrom(new byte[20]) } });
        await receive(ihave);

        // Past the library's default MeshMessageDeliveriesActivation of 5 s and IWantFollowupTime of 3 s.
        await Task.Delay(TimeSpan.FromSeconds(6), token);
        await pubsub.Heartbeat();
        Rpc publish = new();
        publish.Publish.Add(new Message { Topic = topicId, Data = ByteString.CopyFrom([1]) });
        await receive(publish);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(((IRoutingStateContainer)pubsub).Mesh[topicId], Does.Contain(peer), "no delivery score or broken promise prunes the peer");
        Assert.That(verified, Is.EqualTo(1), "the peer's messages still reach the validator");
    }

    // p2p-interface.md StrictNoSign is enforced by the library before the validator.
    [Test]
    public async Task StrictNoSign_drops_a_present_field_before_the_validator_and_still_validates_the_unsigned_copy(
        [Values("from", "seqno", "signature", "key")] string field, [Values] bool empty)
    {
        using IContainer container = BeaconChainTestContainer.Builder().Build();
        await using BeaconP2P p2p = container.Resolve<BeaconP2P>();
        using PubsubRouter pubsub = new(new PeerStore(), p2p.PubsubSettingsForTest);
        List<Message> verified = [];
        pubsub.VerifyMessage = (_, message) => { verified.Add(message.Clone()); return MessageValidity.Ignored; };
        string topicId = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GetEpoch(CurrentSlot)), GossipTopics.BeaconBlock);
        pubsub.GetTopic(topicId);
        (_, _, Func<Rpc, Task> receive) = await ConnectSubscribedPeer(pubsub, topicId);
        Message unsigned = new() { Topic = topicId, Data = ByteString.CopyFrom([1, 2, 3]) };
        Message present = unsigned.Clone();
        ByteString value = empty ? ByteString.Empty : ByteString.CopyFrom([1]);
        switch (field)
        {
            case "from": present.From = value; break;
            case "seqno": present.Seqno = value; break;
            case "signature": present.Signature = value; break;
            case "key": present.Key = value; break;
        }

        // A wire round trip, so an empty field stays present as it would arrive from a peer.
        Rpc signedRpc = new();
        signedRpc.Publish.Add(Message.Parser.ParseFrom(present.ToByteArray()));
        await receive(signedRpc);
        Rpc unsignedRpc = new();
        unsignedRpc.Publish.Add(unsigned);
        await receive(unsignedRpc);

        Assert.That(verified, Is.EqualTo(new[] { unsigned }), "only the unsigned copy reaches the validator");
    }

    private static async Task<(PeerId Peer, List<Rpc> Sent, Func<Rpc, Task> Receive)> ConnectSubscribedPeer(PubsubRouter pubsub, string topicId, string protocol = PubsubRouter.GossipsubProtocolVersionV11)
    {
        PeerId peer = new Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;
        List<Rpc> sent = [];
        TaskCompletionSource dial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ValueTask<IOResult> Write(ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            int offset = 0;
            while ((frame.Span[offset++] & 0x80) != 0) { }
            sent.Add(Rpc.Parser.ParseFrom(frame.Span[offset..]));
            return ValueTask.FromResult(IOResult.Ok);
        }
        typeof(PubsubRouter).GetMethod("OutboundConnection", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pubsub,
            [Multiaddress.Decode($"/ip4/127.0.0.1/tcp/9000/p2p/{peer}"), protocol, dial.Task,
                (Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<IOResult>>)Write,
                (Func<ValueTask>)(static () => ValueTask.CompletedTask), (Func<Task>)(static () => Task.CompletedTask), ConnectionDirection.Unknown]);
        MethodInfo onRpc = typeof(PubsubRouter).GetMethod("OnRpcAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        async Task Receive(Rpc rpc)
        {
            await (Task)onRpc.Invoke(pubsub, [peer, rpc, null, true, CancellationToken.None])!;
            await FlushOutboundAsync(pubsub);
        }
        Rpc subscribe = new();
        subscribe.Subscriptions.Add(new Rpc.Types.SubOpts { Topicid = topicId, Subscribe = true });
        await Receive(subscribe);
        return (peer, sent, Receive);
    }

    private static Task FlushOutboundAsync(PubsubRouter pubsub) =>
        (Task)typeof(PubsubRouter).GetMethod("FlushOutboundAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pubsub, null)!;

    [Test]
    public async Task A_deferred_verdict_from_before_retirement_cannot_complete_the_message_after_rejoining()
    {
        using PubsubRouter pubsub = new(new PeerStore(), new PubsubSettings
        {
            DefaultSignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign,
            GetMessageId = static message => new MessageId(Eth2MessageId.Compute(message.Topic, message.Data.Span)),
        });
        string topicId = GossipTopics.Topic(ForkDigest.Compute(Spec, 0), GossipTopics.BeaconBlock);
        ITopic topic = pubsub.GetTopic(topicId);
        List<Message> validations = [];
        TaskCompletionSource releaseValidators = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pubsub.VerifyMessage = static (_, _) => MessageValidity.Deferred;
        pubsub.OnDeferredMessage = (_, message) =>
        {
            validations.Add(message);
            return releaseValidators.Task;
        };
        (_, _, Func<Rpc, Task> receive) = await ConnectSubscribedPeer(pubsub, topicId);
        Rpc publish = new();
        publish.Publish.Add(new Message { Topic = topicId, Data = ByteString.CopyFrom([1]) });

        try
        {
            await receive(publish);
            Assert.That(pubsub.PendingValidationCount, Is.EqualTo(1));
            topic.Unsubscribe();
            Assert.That(pubsub.PendingValidationCount, Is.Zero);
            topic.Subscribe();
            await receive(publish.Clone());

            Assert.That(validations, Has.Count.EqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pubsub.CompleteValidation(validations[0], MessageValidity.Accepted), Is.False);
                Assert.That(pubsub.CompleteValidation(validations[1], MessageValidity.Accepted), Is.True);
                Assert.That(pubsub.PendingValidationCount, Is.Zero);
            }
        }
        finally
        {
            releaseValidators.SetResult();
        }
    }

    private static GossipRouter CreateRouter(double secondsIntoSlot = 6.0, Func<string, ITopic>? getTopic = null)
    {
        DateTime now = DateTime.UnixEpoch.AddSeconds(Spec.GenesisTime + CurrentSlot * Spec.SecondsPerSlot).AddSeconds(secondsIntoSlot);
        return BeaconTestServices.CreateGossipRouter(Spec, new SlotClock(Spec, new ManualTimestamper(now)), BeaconTestServices.CreateStoreHolding(Spec, Hash256.Zero, CurrentSlot), getTopic: getTopic);
    }

    private static byte[] BlockMessage(ulong slot) => Snappy.CompressToArray(SignedBeaconBlock.Encode(TestChain.CreateBlock(slot, Hash256.Zero)));

    [Test]
    public void Valid_messages_raise_typed_events_with_round_tripped_content()
    {
        GossipRouter router = CreateRouter();
        List<byte[]> received = [];
        router.Consumer().BeaconBlockReceived += (b, _) => received.Add(SignedBeaconBlockCodec.Encode(b, Spec));
        router.Consumer().AggregateAndProofReceived += (a, _) => received.Add(SignedAggregateAndProof.Encode(a));
        router.Consumer().AttesterSlashingReceived += (s, _) => received.Add(AttesterSlashing.Encode(s));

        byte[][] payloads =
        [
            SignedBeaconBlock.Encode(TestChain.CreateBlock(CurrentSlot, Hash256.Zero)),
            SignedAggregateAndProof.Encode(CreateAggregate(CurrentSlot)),
            AttesterSlashing.Encode(new AttesterSlashing { Attestation1 = CreateIndexedAttestation(1, 4), Attestation2 = CreateIndexedAttestation(2, 3) }),
        ];

        string[] names = GossipTopics.SubscribedTopicNames;
        for (int i = 0; i < names.Length; i++)
        {
            router.Handle(names[i], gloasTopic: false, Snappy.CompressToArray(payloads[i]));
        }

        Assert.That(received, Is.EqualTo(payloads), "every message decodes and round-trips through its typed event");
    }

    private static IEnumerable<TestCaseData> DroppedBlockMessageCases()
    {
        yield return new TestCaseData(Bytes.FromHexString("0x8080c0051068656c6c6f"), GossipDropReason.InvalidSnappy)
            .SetName("declared uncompressed length of 11 MiB in 10 bytes");
        yield return new TestCaseData(Bytes.FromHexString("0xffffffff"), GossipDropReason.InvalidSnappy)
            .SetName("corrupt snappy data");
        yield return new TestCaseData(Snappy.CompressToArray([1, 2, 3]), GossipDropReason.InvalidSsz)
            .SetName("payload that is not a valid SSZ block");
        yield return new TestCaseData(BlockMessage(CurrentSlot + 2), GossipDropReason.FutureSlot)
            .SetName("slot two ahead of the wall clock");
    }

    [TestCaseSource(nameof(DroppedBlockMessageCases))]
    public void Invalid_block_messages_are_dropped_and_counted(byte[] message, GossipDropReason reason)
    {
        GossipRouter router = CreateRouter();
        int received = 0;
        router.Consumer().BeaconBlockReceived += (_, _) => received++;

        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, message);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(received, Is.Zero, "no event for a dropped message");
        Assert.That(router.GetDropCount(reason), Is.EqualTo(1), "the drop is counted under its reason");
    }

    [Test]
    public void Block_older_than_one_epoch_above_finality_is_raised()
    {
        ManualTimestamper time = new(DateTime.UnixEpoch.AddSeconds(Spec.GenesisTime + CurrentSlot * Spec.SecondsPerSlot));
        BeaconChainStatusHolder status = new(Spec, time)
        {
            CurrentStatus = new StatusMessageV2 { FinalizedEpoch = Spec.GetEpoch(CurrentSlot) - 2, FinalizedRoot = Hash256.Zero, HeadRoot = Hash256.Zero },
        };
        GossipRouter router = BeaconTestServices.CreateGossipRouter(Spec, new SlotClock(Spec, time), status: status);
        int received = 0;
        router.Consumer().BeaconBlockReceived += (_, _) => received++;

        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, BlockMessage(CurrentSlot - Spec.SlotsPerEpoch - 1));

        Assert.That(received, Is.EqualTo(1));
    }

    [Test]
    public void Slot_boundaries_of_the_basic_sanity_checks_are_inclusive()
    {
        // 11.7 s into the slot leaves 300 ms to the next slot, within MAXIMUM_GOSSIP_CLOCK_DISPARITY.
        GossipRouter router = CreateRouter(secondsIntoSlot: 11.7);
        int received = 0;
        router.Consumer().BeaconBlockReceived += (_, _) => received++;

        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, BlockMessage(CurrentSlot + 1));
        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, BlockMessage(CurrentSlot - Spec.SlotsPerEpoch));

        Assert.That(received, Is.EqualTo(2), "the next slot within disparity and an exactly one-epoch-old block are accepted");
    }

    [Test]
    public void Duplicate_messages_are_dropped_and_counted()
    {
        GossipRouter router = CreateRouter();
        int received = 0;
        router.Consumer().BeaconBlockReceived += (_, _) => received++;
        byte[] message = BlockMessage(CurrentSlot);

        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, message);
        router.Handle(GossipTopics.BeaconBlock, gloasTopic: false, message);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(received, Is.EqualTo(1), "only the first copy raises the event");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(1));
    }

    [Test]
    public void Subscribing_a_digest_subscribes_all_topics_and_rotation_moves_them_to_the_new_digest()
    {
        ForkDigest bpo1Digest = ForkDigest.Compute(Spec, 412_672);
        ForkDigest bpo2Digest = ForkDigest.Compute(Spec, 419_072);
        Dictionary<string, FakeTopic> topics = [];
        GossipRouter router = CreateRouter(getTopic: id => topics[id] = new FakeTopic());
        int blocks = 0;
        router.Consumer().BeaconBlockReceived += (_, _) => blocks++;

        router.SubscribeDigest(bpo1Digest);

        List<string> expectedTopics = [.. GossipTopics.SubscribedTopicNames.Select(name => GossipTopics.Topic(bpo1Digest, name))];

        Assert.That(topics.Keys, Is.EquivalentTo(expectedTopics), "all gossip topics subscribed for the starting digest");

        FakeTopic blockTopicBpo1 = topics[GossipTopics.Topic(bpo1Digest, GossipTopics.BeaconBlock)];
        router.SubscribeDigest(bpo2Digest);
        router.UnsubscribeDigest(bpo1Digest);
        FakeTopic blockTopicBpo2 = topics[GossipTopics.Topic(bpo2Digest, GossipTopics.BeaconBlock)];
        blockTopicBpo2.Deliver(BlockMessage(CurrentSlot));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(blockTopicBpo1.IsSubscribed, Is.False, "old topics are unsubscribed on rotation");
        Assert.That(blockTopicBpo2.IsSubscribed, "new topics are subscribed on rotation");
        Assert.That(topics.Values.Select(static t => t.HasHandlers), Is.All.False, "no topic handler would process a forwarded message again");
        Assert.That(blocks, Is.Zero);
    }

    [Test]
    public void Gloas_topics_are_subscribed_only_on_a_Gloas_digest_and_survive_digest_rotation()
    {
        BeaconChainSpec spec = DataColumnSidecarTestFixture.WithBlobEntry(Sepolia, new BlobScheduleEntry(Sepolia.GloasForkEpoch + 1, 21));
        ForkDigest fuluDigest = ForkDigest.Compute(spec, spec.GloasForkEpoch - 1);
        ForkDigest bpo1Digest = ForkDigest.Compute(spec, spec.GloasForkEpoch);
        ForkDigest bpo2Digest = ForkDigest.Compute(spec, spec.GloasForkEpoch + 1);
        Dictionary<string, FakeTopic> topics = [];
        GossipRouter router = BeaconTestServices.CreateGossipRouter(spec, new SlotClock(spec, new ManualTimestamper(SepoliaSlotStart(FirstGloasSlot + 1).AddSeconds(6))), getTopic: id => topics[id] = new FakeTopic());
        int envelopes = 0;
        router.Consumer().ExecutionPayloadEnvelopeReceived += (_, _) => envelopes++;

        router.SubscribeDigest(fuluDigest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topics.Keys, Has.None.Contain(GossipTopics.ExecutionPayload), "Gloas topics are not part of the fixed pre-Gloas set");
            Assert.That(topics.Keys, Has.None.Contain(GossipTopics.PayloadAttestationMessage));
        }

        router.SubscribeDigest(bpo1Digest);
        string envelopeTopicBpo1 = GossipTopics.Topic(bpo1Digest, GossipTopics.ExecutionPayload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topics.Keys, Does.Contain(envelopeTopicBpo1));
            Assert.That(topics.Keys, Does.Contain(GossipTopics.Topic(bpo1Digest, GossipTopics.PayloadAttestationMessage)), "fork choice consumes PTC votes from gossip");
        }

        router.SubscribeDigest(bpo1Digest);
        Assert.That(topics.Keys.Count(k => k == envelopeTopicBpo1), Is.EqualTo(1));

        router.SubscribeDigest(bpo2Digest);
        router.UnsubscribeDigest(bpo1Digest);
        string envelopeTopicBpo2 = GossipTopics.Topic(bpo2Digest, GossipTopics.ExecutionPayload);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(topics[envelopeTopicBpo1].IsSubscribed, Is.False, "old Gloas topics are unsubscribed on rotation");
        Assert.That(topics.Keys, Does.Contain(envelopeTopicBpo2), "Gloas topics rotate to the new digest automatically");
        Assert.That(topics[envelopeTopicBpo2].IsSubscribed, Is.True);
        Assert.That(envelopes, Is.Zero);
    }

    [Test]
    public void A_topic_joined_by_name_follows_every_pre_Gloas_digest_until_it_is_left()
    {
        BeaconChainSpec spec = DataColumnSidecarTestFixture.WithBlobEntry(Sepolia, new BlobScheduleEntry(Sepolia.GloasForkEpoch - 1, 21));
        ForkDigest[] fuluDigests = [ForkDigest.Compute(spec, spec.GloasForkEpoch - 2), ForkDigest.Compute(spec, spec.GloasForkEpoch - 1)];
        ForkDigest gloasDigest = ForkDigest.Compute(spec, spec.GloasForkEpoch);
        string[] names = [GossipTopics.BeaconAttestationTopicNames[3], GossipTopics.BeaconAttestationTopicNames[5]];
        Dictionary<string, FakeTopic> topics = [];
        bool fails = false;
        GossipRouter router = BeaconTestServices.CreateGossipRouter(spec, new SlotClock(spec, new ManualTimestamper(SepoliaSlotStart(FirstGloasSlot - 1))), getTopic: Create);

        RecordingTopicHandler<string> handler = new(static payload => $"message {payload[0]}");
        router.JoinTopic(names[0], handler);
        router.SubscribeDigest(fuluDigests[0]);
        router.JoinTopic(names[1], handler);
        router.JoinTopic(names[1], handler);
        fails = true;
        Assert.That(() => router.SubscribeDigest(fuluDigests[1]), Throws.InvalidOperationException);
        fails = false;
        router.SubscribeDigest(fuluDigests[1]);
        router.SubscribeDigest(gloasDigest);
        bool[] joined = Subscribed();
        router.LeaveTopic(names[0]);
        bool[] afterLeaving = Subscribed();
        router.UnsubscribeDigest(fuluDigests[0]);
        bool[] afterRotation = Subscribed();

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(joined, Is.EqualTo(new[] { true, true, true, true }), "joined before the first digest, after it, and on a later digest whose first subscription threw");
        Assert.That(topics.Values.Select(static topic => topic.Subscriptions), Is.All.EqualTo(1), "a repeated join subscribes no topic twice");
        Assert.That(afterLeaving, Is.EqualTo(new[] { false, true, false, true }));
        Assert.That(afterRotation, Is.EqualTo(new[] { false, false, false, true }));
        Assert.That(topics.Keys, Has.None.AnyOf(names.Select(name => GossipTopics.Topic(gloasDigest, name)).ToArray()), "not joined on a Gloas digest");
        Assert.That(names.Select(router.IsTopicJoined), Is.EqualTo(new[] { false, true }));

        FakeTopic Create(string id)
        {
            if (fails && names.Any(id.Contains)) throw new InvalidOperationException();
            FakeTopic topic = new();
            topics.Add(id, topic);
            return topic;
        }

        bool[] Subscribed() => [.. fuluDigests.SelectMany(digest => names.Select(name => topics.TryGetValue(GossipTopics.Topic(digest, name), out FakeTopic? topic) && topic.IsSubscribed))];
    }

    [Test]
    public void Topic_handler_gets_the_messages_of_its_topic_while_it_is_joined_and_not_those_of_a_Gloas_digest([Values] bool gloasTopic)
    {
        const string name = "handled_topic";
        RecordingTopicHandler<string> handler = new(static payload => $"message {payload[0]}");
        GossipRouter router = BeaconTestServices.CreateGossipRouter(BeaconChainSpec.Sepolia, new SlotClock(BeaconChainSpec.Sepolia, new ManualTimestamper(SepoliaSlotStart(FirstGloasSlot - 1))));

        router.Handle(name, gloasTopic, Snappy.CompressToArray([0]));
        router.JoinTopic(name, handler);
        router.Handle(name, gloasTopic, Snappy.CompressToArray([1]));
        router.LeaveTopic(name);
        router.Handle(name, gloasTopic, Snappy.CompressToArray([2]));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(handler.Checked, Is.EqualTo(gloasTopic ? Array.Empty<string>() : ["message 1"]));
        Assert.That(router.GetDropCount(GossipDropReason.UnjoinedSubnet), Is.EqualTo(gloasTopic ? 3 : 2));
    }

    [Test]
    public void Messages_of_one_topic_do_not_evict_the_seen_messages_of_another_and_a_repeated_join_keeps_them()
    {
        RecordingTopicHandler<string> quiet = new(static payload => $"message {payload[0]}");
        RecordingTopicHandler<byte[]> flooded = new(static payload => payload);
        GossipRouter router = BeaconTestServices.CreateGossipRouter(BeaconChainSpec.Sepolia, new SlotClock(BeaconChainSpec.Sepolia, new ManualTimestamper(SepoliaSlotStart(FirstGloasSlot - 1))));
        router.JoinTopic("quiet_topic", quiet);
        router.JoinTopic("flooded_topic", flooded);

        router.Handle("quiet_topic", gloasTopic: false, Snappy.CompressToArray([1]));
        for (int i = 0; i <= GossipRouter.SeenCacheSize; i++) router.Handle("flooded_topic", gloasTopic: false, Snappy.CompressToArray([(byte)i, (byte)(i >> 8)]));
        router.JoinTopic("quiet_topic", quiet);
        router.Handle("quiet_topic", gloasTopic: false, Snappy.CompressToArray([1]));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(flooded.Checked.Count, Is.EqualTo(GossipRouter.SeenCacheSize + 1));
        Assert.That(quiet.Checked, Is.EqualTo(new[] { "message 1" }));
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(1));
    }

    private sealed class RecordingTopicHandler<T>(Func<byte[], T> decode) : IGossipMessageHandler<T> where T : class
    {
        public List<T> Checked { get; } = [];

        public int MaxSize => 2;

        public T Decode(ReadOnlySpan<byte> payload, string topic) => decode(payload.ToArray());

        public GossipCheck? Check(T message, PeerId? source)
        {
            Checked.Add(message);
            return GossipCheck.Settle(MessageValidity.Accepted);
        }

        public bool Handle(T message, GossipVerdict verdict) => true;
    }

    public enum EnvelopeCase
    {
        Valid,
        RequestsOverLimit,
        SeenForBlockAndBuilder,
        SeenForBlockFromAnotherBuilder,
        PreGloasSlotNotHeld,
        PreGloasSlotForHeldGloasBlock,
        PreGloasSlotBeforeFinalized,
        BlockNotHeld,
        BlockFailedValidation,
        BlockNotGloas,
        StoredBlockUnreadable,
        BeforeFinalized,
        PayloadBeforeFinalizedForLaterBlock,
        BlockBeforeFinalizedForLaterPayload,
        AtFinalizedStartSlot,
        SlotMismatch,
        ParentRootMismatch,
        BuilderIndexMismatch,
        PrevRandaoMismatch,
        GasLimitMismatch,
        BlockHashMismatch,
        ExecutionRequestsRootMismatch,
        TooManyWithdrawals,
        MaxWithdrawals,
        EmptyTransaction,
        NonEmptyTransactions,
    }

    // validate_execution_payload_envelope_gossip (gloas/p2p-interface.md), in the router's order; an envelope that passes, or whose
    // block is not held yet, is raised for the import pipeline, which checks the signature.
    [TestCase(EnvelopeCase.RequestsOverLimit, MessageValidity.Rejected, GossipDropReason.InvalidSsz, false)]
    [TestCase(EnvelopeCase.SeenForBlockAndBuilder, MessageValidity.Ignored, GossipDropReason.Duplicate, false)]
    [TestCase(EnvelopeCase.SeenForBlockFromAnotherBuilder, MessageValidity.Ignored, null, true)]
    [TestCase(EnvelopeCase.PreGloasSlotNotHeld, MessageValidity.Ignored, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.PreGloasSlotForHeldGloasBlock, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.PreGloasSlotBeforeFinalized, MessageValidity.Ignored, GossipDropReason.BeforeFinalized, false)]
    [TestCase(EnvelopeCase.BlockNotHeld, MessageValidity.Ignored, null, true)]
    [TestCase(EnvelopeCase.BlockFailedValidation, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.BlockNotGloas, MessageValidity.Ignored, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.StoredBlockUnreadable, MessageValidity.Ignored, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.BeforeFinalized, MessageValidity.Ignored, GossipDropReason.BeforeFinalized, false)]
    [TestCase(EnvelopeCase.PayloadBeforeFinalizedForLaterBlock, MessageValidity.Ignored, GossipDropReason.BeforeFinalized, false)]
    [TestCase(EnvelopeCase.BlockBeforeFinalizedForLaterPayload, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.AtFinalizedStartSlot, MessageValidity.Ignored, null, true)]
    [TestCase(EnvelopeCase.SlotMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.ParentRootMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.BuilderIndexMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.PrevRandaoMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.GasLimitMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.BlockHashMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.ExecutionRequestsRootMismatch, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.TooManyWithdrawals, MessageValidity.Rejected, GossipDropReason.InvalidSsz, false)]
    [TestCase(EnvelopeCase.MaxWithdrawals, MessageValidity.Ignored, null, true)]
    [TestCase(EnvelopeCase.EmptyTransaction, MessageValidity.Rejected, GossipDropReason.InvalidField, false)]
    [TestCase(EnvelopeCase.NonEmptyTransactions, MessageValidity.Ignored, null, true)]
    [TestCase(EnvelopeCase.Valid, MessageValidity.Ignored, null, true)]
    public void Envelope_verdict_and_consumption_follow_the_gossip_rules(EnvelopeCase testCase, MessageValidity expected, GossipDropReason? reason, bool raised)
    {
        // Finality before the fork leaves a pre-Gloas payload slot above the finalized slot, so only the slot match can refuse it.
        EnvelopeFixture fixture = new(
            finalizedEpoch: testCase is EnvelopeCase.PreGloasSlotNotHeld or EnvelopeCase.PreGloasSlotForHeldGloasBlock ? Sepolia.GloasForkEpoch - 1 : null);
        SignedExecutionPayloadEnvelope envelope = fixture.Envelope();
        ExecutionPayloadEnvelope message = envelope.Message!;
        switch (testCase)
        {
            case EnvelopeCase.RequestsOverLimit:
                message.ExecutionRequests = new ExecutionRequestsGloas
                {
                    BuilderExits = [.. Enumerable.Range(0, Presets.MaxBuilderExitRequestsPerPayload + 1).Select(static _ => new BuilderExitRequest { SourceAddress = Address.Zero, Pubkey = new BlsPublicKey(new byte[BlsPublicKey.Length]) })],
                };
                break;
            case EnvelopeCase.SeenForBlockAndBuilder:
                fixture.Router.Seen().MarkEnvelopeSeen(fixture.BlockRoot, EnvelopeFixture.BuilderIndex);
                break;
            case EnvelopeCase.SeenForBlockFromAnotherBuilder:
                fixture.Router.Seen().MarkEnvelopeSeen(fixture.BlockRoot, EnvelopeFixture.BuilderIndex + 1);
                break;
            case EnvelopeCase.PreGloasSlotNotHeld:
                message.BeaconBlockRoot = Keccak.OfAnEmptyString;
                message.Payload!.SlotNumber = FirstGloasSlot - 1;
                break;
            case EnvelopeCase.PreGloasSlotForHeldGloasBlock or EnvelopeCase.PreGloasSlotBeforeFinalized:
                message.Payload!.SlotNumber = FirstGloasSlot - 1;
                break;
            case EnvelopeCase.BlockNotHeld:
                message.BeaconBlockRoot = Keccak.OfAnEmptyString;
                break;
            case EnvelopeCase.BlockFailedValidation:
                message.BeaconBlockRoot = Keccak.OfAnEmptyString;
                fixture.FailedBlocks.Add(message.BeaconBlockRoot, message.Payload!.SlotNumber);
                break;
            case EnvelopeCase.BlockNotGloas:
                message.BeaconBlockRoot = fixture.FuluRoot;
                break;
            case EnvelopeCase.StoredBlockUnreadable:
                fixture.CorruptBlock(fixture.BlockRoot);
                break;
            case EnvelopeCase.BeforeFinalized:
                message.BeaconBlockRoot = fixture.FinalizedRoot;
                message.Payload!.SlotNumber = EnvelopeFixture.FinalizedBlockSlot;
                break;
            case EnvelopeCase.PayloadBeforeFinalizedForLaterBlock:
                message.Payload!.SlotNumber = EnvelopeFixture.FinalizedBlockSlot;
                break;
            case EnvelopeCase.BlockBeforeFinalizedForLaterPayload:
                message.BeaconBlockRoot = fixture.FinalizedRoot;
                break;
            case EnvelopeCase.AtFinalizedStartSlot:
                message.BeaconBlockRoot = fixture.FinalizedStartRoot;
                message.Payload!.SlotNumber = EnvelopeFixture.FinalizedStartSlot;
                break;
            case EnvelopeCase.SlotMismatch:
                message.Payload!.SlotNumber = EnvelopeFixture.WallSlot - 1;
                break;
            case EnvelopeCase.ParentRootMismatch:
                message.ParentBeaconBlockRoot = Keccak.OfAnEmptyString;
                break;
            case EnvelopeCase.BuilderIndexMismatch:
                message.BuilderIndex = EnvelopeFixture.BuilderIndex + 1;
                break;
            case EnvelopeCase.PrevRandaoMismatch:
                message.Payload!.PrevRandao = Keccak.OfAnEmptyString;
                break;
            case EnvelopeCase.GasLimitMismatch:
                message.Payload!.GasLimit = 1;
                break;
            case EnvelopeCase.BlockHashMismatch:
                message.Payload!.BlockHash = Keccak.OfAnEmptyString;
                break;
            case EnvelopeCase.ExecutionRequestsRootMismatch:
                message.ExecutionRequests = new ExecutionRequestsGloas
                {
                    Withdrawals = [new WithdrawalRequest { SourceAddress = Address.Zero, ValidatorPubkey = new BlsPublicKey(new byte[BlsPublicKey.Length]), Amount = 1 }],
                };
                break;
            case EnvelopeCase.TooManyWithdrawals or EnvelopeCase.MaxWithdrawals:
                int withdrawals = Presets.MaxWithdrawalsPerPayload + (testCase == EnvelopeCase.TooManyWithdrawals ? 1 : 0);
                message.Payload!.Withdrawals = [.. Enumerable.Range(0, withdrawals).Select(static i => new Nethermind.Merge.Plugin.SszRest.SszWithdrawal { Index = (ulong)i, Address = Address.Zero })];
                break;
            case EnvelopeCase.EmptyTransaction or EnvelopeCase.NonEmptyTransactions:
                message.Payload!.Transactions = [new TransactionGloas { Bytes = [0x02] }, new TransactionGloas { Bytes = testCase == EnvelopeCase.EmptyTransaction ? [] : [0x02] }];
                break;
        }

        MessageValidity validity = fixture.Handle(envelope);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected), "validity");
        Assert.That(fixture.Raised, Is.EqualTo(raised ? 1 : 0), "consumed");
        Assert.That(Enum.GetValues<GossipDropReason>().Sum(fixture.Router.GetDropCount), Is.EqualTo(reason is null ? 0 : 1), "one drop at most");
        if (reason is { } expectedReason)
        {
            Assert.That(fixture.Router.GetDropCount(expectedReason), Is.EqualTo(1), "drop reason");
        }
    }

    // gloas/p2p-interface.md execution_payload, the v1.7.0 reference case: a full 30M-gas parent payload bounds the payload of a 60M-gas bid at
    // (30_000_000 + 30_000_000 / 1024 - 1) / MIN_TRANSACTION_GAS = 7_331 transactions. An empty parent with no held full ancestor leaves the
    // bid's gas limit, 60_000_000 / 4096 = 14_648 transactions.
    [TestCase(true, 7_331, MessageValidity.Ignored)]
    [TestCase(true, 7_332, MessageValidity.Rejected)]
    [TestCase(false, 14_648, MessageValidity.Ignored)]
    [TestCase(false, 14_649, MessageValidity.Rejected)]
    public void Envelope_transaction_count_is_bounded_by_the_closest_full_parent_payload(bool parentFull, int transactions, MessageValidity expected)
    {
        EnvelopeFixture fixture = new();
        Hash256 parentPayloadHash = Keccak.Compute("parent payload");
        Hash256 parentRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot - 1, Hash256.Zero, gasLimit: 30_000_000, blockHash: parentPayloadHash);
        Hash256 root = fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot, parentBlockHash: parentFull ? parentPayloadHash : Keccak.Compute("grandparent payload"));
        SignedExecutionPayloadEnvelope envelope = fixture.Envelope(root);
        envelope.Message!.ParentBeaconBlockRoot = parentRoot;
        envelope.Message.Payload!.Transactions = [.. Enumerable.Range(0, transactions).Select(static _ => new TransactionGloas { Bytes = [0x02] })];

        MessageValidity validity = fixture.Handle(envelope);

        bool passes = expected == MessageValidity.Ignored;
        Assert.That((validity, fixture.Raised, fixture.Router.GetDropCount(GossipDropReason.LimitExceeded)), Is.EqualTo((expected, passes ? 1 : 0, passes ? 0L : 1L)));
    }

    // get_max_payload_gas_limit walks past an empty parent: its 45M bid is not the parent payload, the full 30M grandparent payload both build on is,
    // so the 60M bid's payload is still bounded at 7_331 transactions.
    [TestCase(7_331, MessageValidity.Ignored)]
    [TestCase(7_332, MessageValidity.Rejected)]
    public void Envelope_transaction_count_is_bounded_by_the_full_ancestor_behind_an_empty_parent(int transactions, MessageValidity expected)
    {
        EnvelopeFixture fixture = new();
        Hash256 grandparentPayloadHash = Keccak.Compute("grandparent payload");
        Hash256 grandparentRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot - 2, Hash256.Zero, gasLimit: 30_000_000, blockHash: grandparentPayloadHash);
        Hash256 parentRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot - 1, grandparentRoot, gasLimit: 45_000_000, blockHash: Keccak.Compute("parent payload"),
            parentBlockHash: grandparentPayloadHash);
        Hash256 root = fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot, parentBlockHash: grandparentPayloadHash);
        SignedExecutionPayloadEnvelope envelope = fixture.Envelope(root);
        envelope.Message!.ParentBeaconBlockRoot = parentRoot;
        envelope.Message.Payload!.Transactions = [.. Enumerable.Range(0, transactions).Select(static _ => new TransactionGloas { Bytes = [0x02] })];

        MessageValidity validity = fixture.Handle(envelope);

        bool passes = expected == MessageValidity.Ignored;
        Assert.That((validity, fixture.Raised, fixture.Router.GetDropCount(GossipDropReason.LimitExceeded)), Is.EqualTo((expected, passes ? 1 : 0, passes ? 0L : 1L)));
    }

    // An unreadable ancestor ends the full-ancestor search at the bid's gas limit; it must not make the healthy block read as unreadable.
    [Test]
    public void Envelope_of_a_block_whose_parent_record_is_unreadable_is_bounded_by_the_bid_gas_limit()
    {
        EnvelopeFixture fixture = new();
        Hash256 parentPayloadHash = Keccak.Compute("parent payload");
        Hash256 parentRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot - 1, Hash256.Zero, gasLimit: 30_000_000, blockHash: parentPayloadHash);
        Hash256 root = fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot, parentBlockHash: parentPayloadHash);
        fixture.CorruptBlock(parentRoot);
        SignedExecutionPayloadEnvelope envelope = fixture.Envelope(root);
        envelope.Message!.ParentBeaconBlockRoot = parentRoot;
        envelope.Message.Payload!.Transactions = [.. Enumerable.Range(0, 14_648).Select(static _ => new TransactionGloas { Bytes = [0x02] })];

        MessageValidity validity = fixture.Handle(envelope);

        Assert.That((validity, fixture.Raised, Enum.GetValues<GossipDropReason>().Sum(fixture.Router.GetDropCount)), Is.EqualTo((MessageValidity.Ignored, 1, 0L)),
            "the envelope reaches the consumer, its 14_648 transactions within the 60M bid's bound");
    }

    [Test]
    public void Envelope_for_a_block_not_held_is_checked_against_its_bid_once_the_block_is_stored()
    {
        EnvelopeFixture fixture = new();
        Hash256 lateRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot: Keccak.OfAnEmptyString, store: false);

        MessageValidity early = fixture.Handle(fixture.Envelope(lateRoot));
        fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot: Keccak.OfAnEmptyString, store: true);
        MessageValidity late = fixture.Handle(fixture.Envelope(lateRoot, builderIndex: EnvelopeFixture.BuilderIndex + 1));

        Assert.That((early, fixture.Raised, late), Is.EqualTo((MessageValidity.Ignored, 1, MessageValidity.Rejected)),
            "an unheld root is consumed and not cached, so the stored block's bid decides the next envelope");
    }

    // gloas/p2p-interface.md execution_payload: an envelope for an unseen block MAY be queued; its queue must stay bounded while the import waits.
    [Test]
    public void Envelopes_for_unseen_blocks_are_throttled_past_their_byte_budget_until_the_import_pipeline_ends_their_verdicts()
    {
        EnvelopeFixture fixture = new();
        ulong laterSlot = EnvelopeFixture.WallSlot + 3;
        SignedExecutionPayloadEnvelope Unseen(int index, ulong slot = 0)
        {
            SignedExecutionPayloadEnvelope envelope = fixture.Envelope(Keccak.Compute($"unseen block {index}"));
            envelope.Message!.Payload!.BlockAccessList = new byte[8 * 1024 * 1024];
            envelope.Message.Payload.SlotNumber = slot == 0 ? EnvelopeFixture.WallSlot : slot;
            return envelope;
        }

        int fits = (int)(GossipRouter.UnseenBlockEnvelopeBytes / SignedExecutionPayloadEnvelope.GetLength(Unseen(0)));
        int refusals = 1;
        List<GossipVerdict> queued = [];
        fixture.Router.Consumer().ExecutionPayloadEnvelopeReceived += (_, verdict) =>
        {
            fixture.Router.Consumer().Refuses = refusals-- > 0;
            if (!fixture.Router.Consumer().Refuses) queued.Add(verdict);
        };
        MessageValidity refused = fixture.Handle(Unseen(fits + 1));
        MessageValidity[] filling = [.. Enumerable.Range(0, fits).Select(index => fixture.Handle(Unseen(index)))];
        MessageValidity overBudget = fixture.Handle(Unseen(fits));
        MessageValidity copy = fixture.Handle(Unseen(fits));
        MessageValidity heldBlock = fixture.Handle(fixture.Envelope());
        int raisedWhileFull = fixture.Raised;
        fixture.Timestamper.Set(SepoliaSlotStart(laterSlot).AddSeconds(6));
        MessageValidity whileQueued = fixture.Handle(Unseen(fits, laterSlot));
        foreach (GossipVerdict verdict in queued) verdict.Complete(MessageValidity.Ignored);
        MessageValidity afterDrain = fixture.Handle(Unseen(fits, laterSlot));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(refused, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(filling, Is.All.EqualTo(MessageValidity.Ignored), "an envelope its consumer refuses gives its bytes back");
        Assert.That((overBudget, copy), Is.EqualTo((MessageValidity.Throttled, MessageValidity.Throttled)), "past the budget an envelope is throttled and its id not cached");
        Assert.That(heldBlock, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(raisedWhileFull, Is.EqualTo(fits + 2), "an envelope for a held block is not held to the budget");
        Assert.That(whileQueued, Is.EqualTo(MessageValidity.Throttled), "a charge whose envelope still waits in the import queue never expires");
        Assert.That((afterDrain, fixture.Raised), Is.EqualTo((MessageValidity.Ignored, fits + 3)), "the budget frees once the import pipeline ends the verdicts");
    }

    [Test]
    public void Byte_budget_charge_released_twice_gives_its_bytes_back_once()
    {
        ByteBudget budget = new(maxBytes: 10, maxCharges: 1);
        ByteBudget.Charge charge = budget.TryCharge(10)!;
        bool overBudget = budget.TryCharge(1) is not null;
        charge.Release();
        charge.Release();
        bool refilled = budget.TryCharge(10) is not null;
        bool pastRefill = budget.TryCharge(1) is not null;

        Assert.That((overBudget, refilled, pastRefill, budget.Bytes), Is.EqualTo((false, true, false, 10L)),
            "a repeated release must not free bytes another charge holds");
    }

    [Test]
    public void Held_block_is_decoded_once_for_every_envelope_naming_it()
    {
        EnvelopeFixture fixture = new();
        fixture.Handle(fixture.Envelope());
        long reads = fixture.BlockReads;

        fixture.Handle(fixture.Envelope(builderIndex: EnvelopeFixture.BuilderIndex + 1));
        fixture.Handle(fixture.Envelope(fixture.FuluRoot));
        fixture.Handle(fixture.Envelope(fixture.FuluRoot, builderIndex: 7));
        long afterFirstFulu = fixture.BlockReads;
        fixture.Handle(fixture.Envelope(fixture.FuluRoot, builderIndex: 8));
        (long afterFulu, int raised) = (fixture.BlockReads, fixture.Raised);
        Hash256 unreadableRoot = fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot: Keccak.OfAnEmptyString);
        fixture.CorruptBlock(unreadableRoot);
        MessageValidity first = fixture.Handle(fixture.Envelope(unreadableRoot));
        MessageValidity second = fixture.Handle(fixture.Envelope(unreadableRoot, builderIndex: 7));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((afterFirstFulu - reads, afterFulu - afterFirstFulu), Is.EqualTo((1L, 0L)),
            "a Gloas bid and a held non-Gloas block are both cached after one read");
        Assert.That((first, second, fixture.BlockReads - afterFulu, fixture.Raised - raised), Is.EqualTo((MessageValidity.Ignored, MessageValidity.Ignored, 1L, 0)),
            "an unreadable stored block is read once, then ignored from the cache without raising");
    }

    [Test]
    public void Uncached_store_decodes_are_bounded_per_slot_except_for_the_canonical_block_at_a_recent_slot([Values(0UL, 1UL)] ulong slotsSinceWallSlot)
    {
        EnvelopeFixture fixture = new();
        ulong now = EnvelopeFixture.WallSlot + slotsSinceWallSlot;
        fixture.Timestamper.Set(SepoliaSlotStart(now));
        Hash256[] roots = [.. Enumerable.Range(0, ExecutionPayloadEnvelopeGossipHandler.StoreDecodesPerSlot + 1).Select(i => fixture.PutGloasBlock(EnvelopeFixture.WallSlot, parentRoot: Keccak.Compute([(byte)i])))];
        fixture.Store.SetCanonicalRoot(EnvelopeFixture.WallSlot, fixture.BlockRoot);

        MessageValidity canonical = fixture.Handle(fixture.Envelope(builderIndex: EnvelopeFixture.BuilderIndex + 1));
        MessageValidity[] verdicts = [.. roots.Select(root => fixture.Handle(fixture.Envelope(root, builderIndex: EnvelopeFixture.BuilderIndex + 1)))];
        fixture.Timestamper.Set(SepoliaSlotStart(now + 1));
        MessageValidity nextSlot = fixture.Handle(fixture.Envelope(roots[^1], builderIndex: EnvelopeFixture.BuilderIndex + 2));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(verdicts[..^1], Is.All.EqualTo(MessageValidity.Rejected), "the whole budget is left for these blocks after the canonical one");
        Assert.That((verdicts[^1], fixture.Router.GetDropCount(GossipDropReason.StoreDecodeBudgetSpent)), Is.EqualTo((MessageValidity.Ignored, 1L)), "one past the budget is not decoded");
        Assert.That(canonical, Is.EqualTo(MessageValidity.Rejected), "the canonical block at the current or previous slot is decoded outside the budget");
        Assert.That(nextSlot, Is.EqualTo(MessageValidity.Rejected), "the budget is renewed each slot");
    }

    private static DateTime SepoliaSlotStart(ulong slot) => DateTime.UnixEpoch.AddSeconds(Sepolia.GenesisTime + slot * Sepolia.SecondsPerSlot);

    private sealed class EnvelopeFixture
    {
        public const ulong BuilderIndex = 5;
        public const ulong GasLimit = 60_000_000;
        public static readonly ulong WallSlot = FirstGloasSlot + 3 * Sepolia.SlotsPerEpoch + 1;
        public static readonly ulong FinalizedBlockSlot = FirstGloasSlot + Sepolia.SlotsPerEpoch;
        private static readonly ulong FinalizedEpoch = Sepolia.GloasForkEpoch + 2;
        public static readonly ulong FinalizedStartSlot = FinalizedEpoch * Sepolia.SlotsPerEpoch;
        private static readonly Hash256 BlockHash = Keccak.Compute("payload");

        private readonly MemColumnsDb<BeaconChainDbColumns> _db = new();

        public EnvelopeFixture(ulong? finalizedEpoch = null)
        {
            Store = new BeaconChainStore(_db, Sepolia);
            Timestamper = new ManualTimestamper(SepoliaSlotStart(WallSlot).AddSeconds(6));
            BeaconChainStatusHolder status = new(Sepolia, Timestamper)
            {
                CurrentStatus = new StatusMessageV2 { ForkDigest = SepoliaGloasDigest.ToArray(), FinalizedRoot = Hash256.Zero, FinalizedEpoch = finalizedEpoch ?? FinalizedEpoch, HeadRoot = Hash256.Zero },
            };
            BlockRoot = PutGloasBlock(WallSlot, Hash256.Zero);
            FinalizedRoot = PutGloasBlock(FinalizedBlockSlot, Hash256.Zero);
            FinalizedStartRoot = PutGloasBlock(FinalizedStartSlot, Hash256.Zero);
            SignedBeaconBlock fulu = CreateMinimalBlock(FirstGloasSlot - 1);
            FuluRoot = SszRoots.HashTreeRoot(fulu.Message!);
            Store.PutBlock(FuluRoot, fulu);
            Router = BeaconTestServices.CreateGossipRouter(Sepolia, new SlotClock(Sepolia, Timestamper), Store, status, FailedBlocks);
            Router.Consumer().ExecutionPayloadEnvelopeReceived += (_, _) => Raised++;
        }

        public GossipRouter Router { get; }
        public FailedBlockRoots FailedBlocks { get; } = new();
        public BeaconChainStore Store { get; }
        public ManualTimestamper Timestamper { get; }
        public Hash256 BlockRoot { get; }
        public Hash256 FinalizedRoot { get; }
        public Hash256 FinalizedStartRoot { get; }
        public Hash256 FuluRoot { get; }
        public int Raised { get; private set; }
        public long BlockReads => ((MemDb)_db.GetColumnDb(BeaconChainDbColumns.Blocks)).ReadsCount;
        public void CorruptBlock(Hash256 root) => _db.GetColumnDb(BeaconChainDbColumns.Blocks)[root.Bytes] = [0xFF];

        public Hash256 PutGloasBlock(ulong slot, Hash256 parentRoot, bool store = true, ulong gasLimit = GasLimit, Hash256? blockHash = null, Hash256? parentBlockHash = null)
        {
            SignedBeaconBlockGloas block = CreateMinimalGloasBlock(slot, parentRoot);
            ExecutionPayloadBid bid = block.Message!.Body!.SignedExecutionPayloadBid!.Message!;
            bid.BuilderIndex = BuilderIndex;
            bid.GasLimit = gasLimit;
            bid.BlockHash = blockHash ?? BlockHash;
            bid.ParentBlockHash = parentBlockHash ?? bid.ParentBlockHash;
            bid.ExecutionRequestsRoot = SszRoots.HashTreeRoot(new ExecutionRequestsGloas());
            Hash256 root = SszRoots.HashTreeRoot(block.Message);
            if (store)
            {
                Store.PutForkedBlock(root, new ForkedSignedBeaconBlock.OfGloas(block));
            }

            return root;
        }

        public SignedExecutionPayloadEnvelope Envelope(Hash256? blockRoot = null, ulong builderIndex = BuilderIndex) => new()
        {
            Message = new ExecutionPayloadEnvelope
            {
                Payload = new ExecutionPayloadGloas { SlotNumber = WallSlot, BlockHash = BlockHash, GasLimit = GasLimit, Withdrawals = [] },
                ExecutionRequests = new ExecutionRequestsGloas(),
                BuilderIndex = builderIndex,
                BeaconBlockRoot = blockRoot ?? BlockRoot,
                ParentBeaconBlockRoot = Hash256.Zero,
            },
            Signature = new BlsSignature(new byte[BlsSignature.Length]),
        };

        public MessageValidity Handle(SignedExecutionPayloadEnvelope envelope) =>
            Router.Handle(GossipTopics.ExecutionPayload, gloasTopic: true, Snappy.CompressToArray(SignedExecutionPayloadEnvelope.Encode(envelope)));
    }

    internal static SignedAggregateAndProof CreateAggregate(ulong slot) => new()
    {
        Message = new AggregateAndProof
        {
            AggregatorIndex = 7,
            Aggregate = new Attestation
            {
                AggregationBits = new BitArray(8) { [0] = true },
                Data = new AttestationData
                {
                    Slot = slot,
                    Index = 0,
                    BeaconBlockRoot = Hash256.Zero,
                    Source = new Checkpoint { Epoch = 1, Root = Hash256.Zero },
                    Target = new Checkpoint { Epoch = Spec.GetEpoch(slot), Root = Hash256.Zero },
                },
                CommitteeBits = new BitArray(64) { [0] = true },
            },
        },
    };

    private static IndexedAttestation CreateIndexedAttestation(ulong sourceEpoch, ulong targetEpoch) => new()
    {
        AttestingIndices = [1, 2, 3],
        Data = new AttestationData
        {
            Slot = CurrentSlot,
            Index = 0,
            BeaconBlockRoot = Hash256.Zero,
            Source = new Checkpoint { Epoch = sourceEpoch, Root = Hash256.Zero },
            Target = new Checkpoint { Epoch = targetEpoch, Root = Hash256.Zero },
        },
    };

    private sealed class FakeTopic : ITopic
    {
        private static readonly PeerId DeliveringPeer = new Nethermind.Libp2p.Core.Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;

        public event Action<PeerId, byte[]>? OnMessage;

        public bool IsSubscribed { get; private set; }
        public int Subscriptions { get; private set; }
        public bool HasHandlers => OnMessage is not null;
        public void Subscribe()
        {
            IsSubscribed = true;
            Subscriptions++;
        }

        public void Unsubscribe() => IsSubscribed = false;
        public void Publish(byte[] value) { }
        public void Publish(IMessage value) { }
        public void Deliver(byte[] message) => OnMessage?.Invoke(DeliveringPeer, message);
    }
}
