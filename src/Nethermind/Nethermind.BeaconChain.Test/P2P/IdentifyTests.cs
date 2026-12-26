// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.BeaconChain.P2P;
using Nethermind.Core;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Protocols;
using Nethermind.Network.Libp2p;
using NSubstitute;
using IdentifyMessage = Nethermind.Libp2p.Protocols.Identify.Dto.Identify;

namespace Nethermind.BeaconChain.Test.P2P;

// One test changes the process-wide ProductInfo.PublicClientId.
[NonParallelizable]
public class IdentifyTests
{
    private const string IdentifyProtocolId = "/ipfs/id/1.0.0";
    private const string IdentifyPushProtocolId = "/ipfs/id/push/1.0.0";
    private const string ServerAgent = "test-server/identify-1.0.0";
    private const int MaxIdentifyMessageSize = 8 * 1024;

    [Test]
    public void Recording_admitted_peer_metadata_evicts_inactive_entries_at_capacity()
    {
        const int capacity = 3;
        BeaconPeerStore store = new(capacity);
        Identity[] peers = [.. Enumerable.Range(0, capacity + 1).Select(_ => new Identity())];
        foreach (Identity peer in peers)
        {
            BeaconP2P.RecordIdentify(store, peer.PeerId, new IdentifyResult
            {
                PeerId = peer.PeerId,
                AgentVersion = ServerAgent,
                Protocols = [IdentifyProtocolId],
                SignedPeerRecord = SigningHelper.CreateSignedEnvelope(peer, [], 1),
                PeerRecordSequence = 1,
            }, []);
        }

        Assert.That(store.TryGetPeerInfo(peers[0].PeerId, out _), Is.False, "the oldest inactive peer must not survive capacity pressure");
        foreach (Identity peer in peers.Skip(1))
        {
            PeerMetadata info = StoredMetadata(store, peer.PeerId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(info.AgentVersion, Is.EqualTo(ServerAgent));
                Assert.That(info.SupportedProtocols, Is.EqualTo(new[] { IdentifyProtocolId }));
                Assert.That(info.PeerRecordSequence, Is.EqualTo(1UL));
            }
        }

        store.SetSupportedProtocols(peers[0].PeerId, [IdentifyProtocolId]);
        Assert.That(StoredMetadata(store, peers[0].PeerId).SignedPeerRecord, Is.Null, "a new entry must not inherit an evicted Identify record");
    }

    public enum Answer
    {
        Valid,
        KeyOfAnotherPeer,
        RecordSignedByAnotherPeer,
        NoRecord,
        NoAgentVersion,
        MalformedRecord,
    }

    public enum IdentifyReader
    {
        BeaconDial,
        SharedDial,
        SharedPushListener,
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Identify_advertises_its_own_protocol_id_once_and_the_client_agent_string(CancellationToken token)
    {
        await using BeaconP2P server = PeerSessionNodes.Create().P2P;
        await using BeaconP2P client = PeerSessionNodes.Create().P2P;
        await server.StartAsync(token);
        await client.StartAsync(token);

        ISession session = await PeerSessionNodes.DialAsync(client, server, token);
        BeaconP2P.SessionInfo info = await client.GetSessionInfoAsync(session, token);
        string[] advertised = info.Identify?.Protocols.ToArray() ?? [];

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(advertised.Count(static id => id == IdentifyProtocolId), Is.EqualTo(1), "identify is advertised once");
        Assert.That(advertised.Count(static id => id == IdentifyPushProtocolId), Is.EqualTo(1), "identify push is advertised once");
        Assert.That(advertised, Does.Contain("/eth2/beacon_chain/req/status/2/ssz_snappy"), "the rest of the stack is still advertised");
        Assert.That(advertised, Has.None.Contains("/light_client_"), "light-client data is requested but never served");
        Assert.That(info.AgentVersion, Is.EqualTo(BeaconP2P.ClientAgentVersion), "the agent string a peer reads is the one the API reports");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Identify_push_advertises_the_identify_protocol_id_once(CancellationToken token)
    {
        await using BeaconP2P server = PeerSessionNodes.Create().P2P;
        await using BeaconP2P client = PeerSessionNodes.Create().P2P;
        await server.StartAsync(token);
        await client.StartAsync(token);

        ISession session = await PeerSessionNodes.DialAsync(client, server, token);
        await client.GetSessionInfoAsync(session, token);
        PeerId peerId = server.LocalPeerId ?? throw new InvalidOperationException("The listener has no peer identity");
        client.SetSupportedProtocolsForTest(peerId, []);

        Multiaddress extra = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/1/p2p/{server.LocalPeerId}");
        server.LocalPeerForTest!.ListenAddresses.Add(extra);
        await PeerSessionNodes.WaitUntilAsync(() => client.GetPeerMetadata(peerId)?.SupportedProtocols is { Count: > 0 },
            "the client never applied the server's identify push", token);

        Assert.That((client.GetPeerMetadata(peerId)?.SupportedProtocols ?? []).Count(static id => id == IdentifyProtocolId), Is.EqualTo(1));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_session_reads_the_agent_version_from_one_identify_exchange([Values] bool nodeDials, CancellationToken token)
    {
        CountingStackSettings? answers = null;
        int holdAnswer = 0;
        TaskCompletionSource answerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using PlainPeer server = await PlainPeer.StartAsync(settings => new CountingIdentifyProtocol(answers = new CountingStackSettings(settings), async () =>
        {
            if (Volatile.Read(ref holdAnswer) != 0)
            {
                answerStarted.TrySetResult();
                await releaseAnswer.Task.WaitAsync(token);
            }
        }), token, pingOnDial: true, identity: new Identity(privateKey: null, KeyType.Secp256K1));
        Multiaddress address = server.Address;

        // The library's own peer identifies exactly once, which fixes what one answer costs the counter.
        await using ServiceProvider plainServices = new ServiceCollection().AddLibp2p(static builder => builder).BuildServiceProvider();
        await using (ILocalPeer plain = plainServices.GetRequiredService<IPeerFactory>().Create(new Identity(privateKey: null, KeyType.Secp256K1)))
        {
            await plain.DialAsync(address, token);
        }

        int oneAnswer = answers!.Reads;
        await using BeaconP2P client = PeerSessionNodes.Create().P2P;
        await client.StartAsync(token);
        Volatile.Write(ref holdAnswer, 1);
        Task<ISession> dial = nodeDials
            ? client.DialPeerAsync(address, token)
            : PeerSessionNodes.DialFromPlainPeerAsync(server.Peer, client, token);
        try
        {
            await answerStarted.Task.WaitAsync(token);
            Assert.That(client.TryGetEstablishedSession(server.Peer.Identity.PeerId, out ISession? pending), Is.True);
            Assert.That(client.GetSessionInfoAsync(pending!, token).IsCompleted, Is.False, "session information waits for identify in either direction");
            if (nodeDials)
            {
                Assert.That(dial.IsCompleted, Is.False, "a working session is handed back only after identify completes");
            }
        }
        finally
        {
            releaseAnswer.TrySetResult();
        }

        ISession session = await dial;
        if (!nodeDials)
        {
            Assert.That(client.TryGetEstablishedSession(server.Peer.Identity.PeerId, out ISession? inbound), Is.True);
            session = inbound!;
        }

        BeaconP2P.SessionInfo info = await client.GetSessionInfoAsync(session, token);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(oneAnswer, Is.Positive, "fixture: an identify answer reads the advertised protocols");
        Assert.That(info.AgentVersion, Is.EqualTo(ServerAgent));
        Assert.That(answers.Reads - oneAnswer, Is.EqualTo(oneAnswer), "the session asked for identify once");
        Assert.That(info.Identify?.Protocols, Does.Contain(IdentifyProtocolId), "the answer is kept in the session information");
        Assert.That(client.HasRecordedPeerInfoForTest(server.Peer.Identity.PeerId), Is.False, "identify metadata is recorded only after admission");
    }

    [TestCase(Answer.Valid, PeerRecordsVerificationPolicy.RequireCorrect, true)]
    [TestCase(Answer.Valid, PeerRecordsVerificationPolicy.RequireWithWarning, true)]
    [TestCase(Answer.KeyOfAnotherPeer, PeerRecordsVerificationPolicy.DoesNotRequire, false)]
    [TestCase(Answer.RecordSignedByAnotherPeer, PeerRecordsVerificationPolicy.RequireCorrect, false)]
    [TestCase(Answer.RecordSignedByAnotherPeer, PeerRecordsVerificationPolicy.RequireWithWarning, true)]
    [TestCase(Answer.NoRecord, PeerRecordsVerificationPolicy.RequireCorrect, false)]
    [TestCase(Answer.NoRecord, PeerRecordsVerificationPolicy.RequireWithWarning, true)]
    [TestCase(Answer.NoAgentVersion, PeerRecordsVerificationPolicy.RequireCorrect, true)]
    [TestCase(Answer.MalformedRecord, PeerRecordsVerificationPolicy.RequireCorrect, false)]
    [TestCase(Answer.MalformedRecord, PeerRecordsVerificationPolicy.RequireWithWarning, true)]
    public async Task An_identify_answer_is_accepted_only_for_the_authenticated_peer(Answer answer, PeerRecordsVerificationPolicy policy, bool accepted)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        Identity other = new(privateKey: null, KeyType.Secp256K1);
        IdentifyMessage message = AnswerOf(answer == Answer.KeyOfAnotherPeer ? other : remote,
            answer switch { Answer.NoRecord => null, Answer.RecordSignedByAnotherPeer => other, _ => remote }, 7, IdentifyProtocolId);
        if (answer == Answer.NoAgentVersion)
        {
            message.ClearAgentVersion();
        }

        if (answer == Answer.MalformedRecord)
        {
            message.SignedPeerRecord = ByteString.CopyFrom([0x0a, 0xff]);
        }

        Libp2p.Core.State session = SessionWith(remote);
        BeaconPeerStore peerStore = new();
        IdentifyProtocolSettings settings = new() { PeerRecordsVerificationPolicy = policy };

        if (!accepted)
        {
            await Assert.ThrowsAsync<PeerConnectionException>(async () => await VerifyAndRecord(message, session, settings, peerStore));
            return;
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(await VerifyAndRecord(message, session, settings, peerStore),
            answer == Answer.NoAgentVersion ? Is.Null : Is.EqualTo(ServerAgent), "the agent string is unknown only when the answer carries none");
        PeerMetadata stored = StoredMetadata(peerStore, remote.PeerId);
        Assert.That(stored.SupportedProtocols, Is.EqualTo(new[] { IdentifyProtocolId }));
        bool verified = answer is Answer.Valid or Answer.NoAgentVersion;
        Assert.That(stored.PeerRecordSequence, Is.EqualTo(verified ? 7UL : null), "only a verified record's sequence is kept");
        Assert.That(stored.SignedPeerRecord, verified ? Is.EqualTo(message.SignedPeerRecord) : Is.Null,
            "pubsub peer exchange hands out the stored record, so only a verified one is stored");
    }

    [TestCase(4UL, false, false)]
    [TestCase(5UL, false, false)]
    [TestCase(6UL, false, true)]
    [TestCase(6UL, true, false)]
    public async Task A_later_identify_answer_replaces_the_stored_record_only_when_it_verifies_and_its_sequence_is_newer(ulong seq, bool signedByAnother, bool replaces)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        Libp2p.Core.State session = SessionWith(remote);
        BeaconPeerStore peerStore = new();
        IdentifyProtocolSettings settings = new() { PeerRecordsVerificationPolicy = PeerRecordsVerificationPolicy.RequireWithWarning };
        IdentifyMessage first = AnswerOf(remote, remote, 5, "/stored");
        IdentifyMessage later = AnswerOf(remote, signedByAnother ? new Identity(privateKey: null, KeyType.Secp256K1) : remote, seq, "/later");
        await VerifyAndRecord(first, session, settings, peerStore);

        await VerifyAndRecord(later, session, settings, peerStore);

        PeerMetadata stored = StoredMetadata(peerStore, remote.PeerId);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(stored.SupportedProtocols, Is.EqualTo(new[] { "/later" }));
        Assert.That(stored.PeerRecordSequence, Is.EqualTo(replaces ? seq : 5UL));
        Assert.That(stored.SignedPeerRecord, Is.EqualTo(replaces ? later.SignedPeerRecord : first.SignedPeerRecord));
    }

    public enum AddressSource { Addresses, SignedRecord, IdentifyPush }

    [Test]
    public void Subscribing_during_publication_receives_the_address_once([Values] AddressSource source)
    {
        Identity remote = new();
        Multiaddress address = AddressOf(remote);
        PeerStore inner = new();
        BeaconPeerStore store = new(inner);
        List<Multiaddress[]> live = [];
        List<Multiaddress[]> replayed = [];
        store.OnNewPeer += live.Add;
        // Subscribe after the inner store has published to the wrapper, before the wrapper delivers the update.
        inner.OnNewPeer += _ => store.OnNewPeer += replayed.Add;

        if (source == AddressSource.Addresses)
        {
            store.Discover([address]);
        }
        else
        {
            ByteString envelope = SigningHelper.CreateSignedEnvelope(remote, [address], 1);
            if (source == AddressSource.SignedRecord)
            {
                store.Discover(envelope);
            }
            else
            {
                IdentifyResult answer = new() { PeerId = remote.PeerId, SignedPeerRecord = envelope, PeerRecordSequence = 1 };
                store.RecordIdentify(remote.PeerId, [], answer, new BeaconPeerStore.PushSource(ContextFor(SessionWith(remote)), static (_, _) => true));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(live, Is.EqualTo(new[] { new[] { address } }));
            Assert.That(replayed, Is.EqualTo(live));
        }
    }

    [Test]
    public void Preliminary_sequence_check_leaves_address_parsing_to_the_verifying_store()
    {
        Identity remote = new();
        SignedEnvelope envelope = SignedEnvelope.Parser.ParseFrom(SigningHelper.CreateSignedEnvelope(remote, [], 1));
        // An unknown field and an invalid nested AddressInfo should be skipped as opaque fields.
        envelope.Payload = ByteString.CopyFrom([0x20, 1, 0x1a, 1, 0, .. envelope.Payload]);
        ByteString encoded = envelope.ToByteString();
        IPeerStore inner = Substitute.For<IPeerStore>();
        BeaconPeerStore store = new(inner);

        store.Discover(encoded);

        inner.Received(1).Discover(encoded);
    }

    [Test]
    public void Preliminary_sequence_check_ignores_truncated_fields([Values] bool inPayload)
    {
        ByteString encoded = SigningHelper.CreateSignedEnvelope(new Identity(), [], 1);
        if (inPayload)
        {
            SignedEnvelope envelope = SignedEnvelope.Parser.ParseFrom(encoded);
            envelope.Payload = AppendTruncatedField(envelope.Payload);
            encoded = envelope.ToByteString();
        }
        else
        {
            encoded = AppendTruncatedField(encoded);
        }
        IPeerStore inner = Substitute.For<IPeerStore>();
        BeaconPeerStore store = new(inner);

        store.Discover(encoded);

        inner.DidNotReceive().Discover(encoded);

        static ByteString AppendTruncatedField(ByteString bytes) => ByteString.CopyFrom([.. bytes, 0x1a, 4, 0x0a]);
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Verifying_a_signed_record_does_not_block_session_registration(CancellationToken token)
    {
        Identity remote = new();
        ByteString envelope = SigningHelper.CreateSignedEnvelope(remote, [AddressOf(remote)], 1);
        TaskCompletionSource verifying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        IPeerStore inner = Substitute.For<IPeerStore>();
        inner.When(store => store.Discover(envelope)).Do(_ =>
        {
            verifying.SetResult();
            release.Wait(token);
        });
        BeaconPeerStore store = new(inner);
        PeerId other = new Identity().PeerId;
        Task discovery = Task.Run(() => store.Discover(envelope), token);
        Task registration = Task.CompletedTask;
        try
        {
            await verifying.Task.WaitAsync(token);
            registration = Task.Run(() =>
            {
                store.Retain(other);
                store.TryGetPeerInfo(other, out _);
                store.Release(other);
            }, token);
            await registration.WaitAsync(TimeSpan.FromSeconds(5), token);
            Received.InOrder(() =>
            {
                inner.Retain(other);
                inner.TryGetPeerInfo(other, out _);
                inner.Release(other);
            });
        }
        finally
        {
            release.Set();
            await Task.WhenAll(discovery, registration);
        }
    }

    [Test]
    public async Task A_passive_identify_record_sets_the_sequence_without_announcing_addresses(
        [Values(4UL, 5UL, 6UL)] ulong nextSequence, [Values] bool fromSession, [Values] bool configured)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        BeaconPeerStore store = new();
        IdentifyMessage initial = AnswerOf(remote, remote, 5, "/initial");
        List<Multiaddress[]> announced = [];
        store.OnNewPeer += announced.Add;
        await VerifyAndRecord(initial, SessionWith(remote), new IdentifyProtocolSettings(), store);

        PeerMetadata passive = StoredMetadata(store, remote.PeerId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(passive.SignedPeerRecord, Is.EqualTo(initial.SignedPeerRecord));
            Assert.That(passive.Addresses, Is.Null);
            Assert.That(announced, Is.Empty);
        }

        Multiaddress original = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/9001/p2p/{remote.PeerId}");
        store.Discover([original], isTrusted: configured);
        announced.Clear();
        Multiaddress update = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/9002/p2p/{remote.PeerId}");
        ByteString envelope = SigningHelper.CreateSignedEnvelope(remote, [update], nextSequence);
        store.Discover(envelope, fromSession ? SessionWith(remote) : null);

        bool newer = nextSequence > 5;
        bool addressChanges = newer && (fromSession || !configured);
        PeerMetadata stored = StoredMetadata(store, remote.PeerId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored.PeerRecordSequence, Is.EqualTo(newer ? nextSequence : 5UL));
            Assert.That(stored.SignedPeerRecord, Is.EqualTo(newer ? envelope : initial.SignedPeerRecord));
            Assert.That(stored.Addresses, Is.EqualTo(addressChanges ? new[] { update } : new[] { original }));
            Assert.That(announced.SelectMany(static addresses => addresses), Is.EqualTo(addressChanges ? new[] { update } : []));
        }

        if (newer && configured && !fromSession)
        {
            store.Discover(envelope, SessionWith(remote));
            Assert.That(StoredMetadata(store, remote.PeerId).Addresses, Is.EqualTo(new[] { update }),
                "the authenticated session may apply addresses deferred by peer exchange");
        }
    }

    [Test]
    public async Task A_bounded_protocol_list_is_kept_however_many_ids_an_answer_lists([Values] bool beaconDial)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        IdentifyMessage message = AnswerOf(remote, remote, 1, new string('p', 129));
        message.Protocols.AddRange(Enumerable.Range(0, 200).Select(static i => $"/protocol/{i}"));
        BeaconPeerStore peerStore = new();

        if (beaconDial)
        {
            await VerifyAndRecord(message, SessionWith(remote), new IdentifyProtocolSettings(), peerStore);
        }
        else
        {
            await ReadIdentify(message, SessionWith(remote), new IdentifyProtocolSettings(), peerStore);
        }
        IReadOnlyList<string> stored = StoredMetadata(peerStore, remote.PeerId).SupportedProtocols ?? [];

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(stored, Has.Count.EqualTo(64));
        Assert.That(stored[0], Is.EqualTo("/protocol/0"), "an id over the length bound is dropped, not truncated into another id");
    }

    [Test]
    public async Task An_identify_answer_is_refused_from_a_declared_length_past_the_bound(
        [Values(MaxIdentifyMessageSize, MaxIdentifyMessageSize + 1, 256 * 1024 * 1024)] int declared,
        [Values] IdentifyReader reader)
    {
        TimeSpan bound = TimeSpan.FromSeconds(10);
        Channel channel = new();
        ISessionContext context = ContextFor(SessionWith(new Identity(privateKey: null, KeyType.Secp256K1)));

        Task read = (reader switch
        {
            IdentifyReader.SharedDial => new IdentifyProtocol(new ProtocolStackSettings(), peerStore: new PeerStore()).DialAsync(channel, context),
            IdentifyReader.SharedPushListener => new IdentifyPushProtocol(new ProtocolStackSettings(), peerStore: new PeerStore()).ListenAsync(channel, context),
            _ => new IdentifyProtocol(new ProtocolStackSettings()).DialAsync(channel, context),
        }).WaitAsync(bound);
        await channel.Reverse.WriteVarintAsync(declared).AsTask().WaitAsync(bound);
        await channel.Reverse.WriteEofAsync().AsTask().WaitAsync(bound);

        if (declared > MaxIdentifyMessageSize)
        {
            await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => read);
        }
        else
        {
            await Assert.ThrowsAsync<ChannelClosedException>(() => read, "a length within the bound goes on to read the body");
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Passing_inbound_status_does_not_allow_identify_push_before_admission(CancellationToken token)
    {
        BeaconPeerManager? manager = null;
        PeerSessionNodes.Node local = PeerSessionNodes.Create(peerPool: new(() => manager ?? throw new InvalidOperationException()));
        await using BeaconP2P host = local.P2P;
        manager = local.CreatePeerManager();
        await host.StartAsync(token);
        ISessionListenerProtocol push = host.LocalPeerForTest?.GetProtocol<BeaconP2P.AdmittedIdentifyPushProtocol>()
            ?? throw new AssertionException("Identify Push must be registered");
        Identity remote = new();
        string address = AddressOf(remote).ToString();
        manager.ReserveDialingForTest(address);
        manager.OnInboundStatus(remote.PeerId, local.StatusHolder.CurrentStatus);
        Assert.That(manager.IsAdmitted(remote.PeerId), Is.True, "a pending peer may already request data");

        Channel channel = new();
        Task sending = channel.Reverse.WriteSizeAndProtobufAsync(AnswerOf(remote, remote, 1, "/pushed")).AsTask();
        await push.ListenAsync(channel, ContextFor(SessionWith(remote))).WaitAsync(token);
        await sending.WaitAsync(token);

        Assert.That(host.HasRecordedPeerInfoForTest(remote.PeerId), Is.False);
    }

    public enum PushAdmission { Refused, RevokedDuringPush, ClosedDuringPush, Admitted }

    [Test]
    public async Task An_identify_push_updates_only_admitted_peer_metadata([Values] PushAdmission admission, [Values] bool saturated)
    {
        TimeSpan bound = TimeSpan.FromSeconds(10);
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        BeaconPeerStore peerStore = new();
        peerStore.SetSupportedProtocols(remote.PeerId, ["/stored"]);
        int announcements = 0;
        peerStore.OnNewPeer += _ => announcements++;

        using CancellationTokenSource connection = new();
        ISessionContext context = ContextFor(SessionWith(remote));
        context.Token.Returns(connection.Token);
        Channel channel = new();
        bool allowed = admission != PushAdmission.Refused;
        Task listen = new BeaconP2P.AdmittedIdentifyPushProtocol(new ProtocolStackSettings(), new IdentifyProtocolSettings(), peerStore,
            (peerId, _) => allowed && peerId == remote.PeerId)
            .ListenAsync(channel, context).WaitAsync(bound);
        string[] protocols = saturated
            ? [.. Enumerable.Range(0, BeaconP2P.MaxIdentifyProtocols).Select(static i => $"/other/{i}")]
            : ["/pushed"];
        if (allowed)
        {
            Assert.That(listen.IsCompleted, Is.False);
            if (admission == PushAdmission.RevokedDuringPush) allowed = false;
            if (admission == PushAdmission.ClosedDuringPush) connection.Cancel();
            IdentifyMessage answer = AnswerOf(remote, remote, 1, "/pushed");
            answer.Protocols.Clear();
            answer.Protocols.AddRange(protocols);
            if (saturated) answer.Protocols.Add("/wanted-after-the-bound");
            await channel.Reverse.WriteSizeAndProtobufAsync(answer).AsTask().WaitAsync(bound);
        }
        await listen;

        bool admitted = admission == PushAdmission.Admitted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StoredMetadata(peerStore, remote.PeerId).SupportedProtocols, Is.EqualTo(admitted ? protocols : ["/stored"]));
            Assert.That(announcements, Is.EqualTo(admitted ? 1 : 0));
        }
    }

    [Test]
    public async Task A_partial_identify_push_preserves_omitted_fields([Values] bool protocolsOnly)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        BeaconPeerStore peerStore = new();
        IdentifyProtocolSettings settings = new() { PeerRecordsVerificationPolicy = PeerRecordsVerificationPolicy.RequireCorrect };
        IdentifyMessage original = AnswerOf(remote, remote, 1, "/stored");
        await VerifyAndRecord(original, SessionWith(remote), settings, peerStore);
        IdentifyMessage update = new();
        if (protocolsOnly) update.Protocols.Add("/pushed");
        else update.AgentVersion = "updated-agent";
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(SessionWith(remote));
        Channel channel = new();

        Task listen = new BeaconP2P.AdmittedIdentifyPushProtocol(new ProtocolStackSettings(), settings, peerStore, static (_, _) => true)
            .ListenAsync(channel, context);
        await channel.Reverse.WriteSizeAndProtobufAsync(update).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await listen.WaitAsync(TimeSpan.FromSeconds(10));

        PeerMetadata stored = StoredMetadata(peerStore, remote.PeerId);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(stored.AgentVersion, Is.EqualTo(protocolsOnly ? ServerAgent : "updated-agent"));
        Assert.That(stored.SupportedProtocols, Is.EqualTo(new[] { protocolsOnly ? "/pushed" : "/stored" }));
        Assert.That(stored.SignedPeerRecord, Is.EqualTo(original.SignedPeerRecord));
        Assert.That(stored.PeerRecordSequence, Is.EqualTo(1UL));
    }

    [Test]
    public async Task An_identify_push_still_rejects_a_supplied_foreign_key_or_invalid_record([Values] bool foreignKey)
    {
        Identity remote = new(privateKey: null, KeyType.Secp256K1);
        IdentifyMessage update = new();
        if (foreignKey) update.PublicKey = new Identity(privateKey: null, KeyType.Secp256K1).PublicKey.ToByteString();
        else update.SignedPeerRecord = ByteString.Empty;
        IdentifyProtocolSettings settings = new() { PeerRecordsVerificationPolicy = PeerRecordsVerificationPolicy.RequireCorrect };

        Channel channel = new();
        Task listen = new BeaconP2P.AdmittedIdentifyPushProtocol(new ProtocolStackSettings(), settings, new BeaconPeerStore(), static (_, _) => true)
            .ListenAsync(channel, ContextFor(SessionWith(remote)));
        await channel.Reverse.WriteSizeAndProtobufAsync(update);
        await Assert.ThrowsAsync<PeerConnectionException>(async () => await listen.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>An empty Identify response is refused without consuming the bytes after its length prefix.</summary>
    [TestCase(new byte[] { 0x00 })]
    // The longest zero encoding the library varint reader accepts: it reads at most five bytes for a length.
    [TestCase(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x00 })]
    public async Task An_identify_answer_declaring_no_bytes_is_refused_without_reading_what_follows(byte[] declared)
    {
        TimeSpan bound = TimeSpan.FromSeconds(10);
        byte[] body = new byte[256 * 1024];
        Channel channel = new();
        IdentifyProtocol probe = new(new ProtocolStackSettings());

        Task read = probe.DialAsync(channel, ContextFor(SessionWith(new Identity(privateKey: null, KeyType.Secp256K1)))).WaitAsync(bound);
        await channel.Reverse.WriteAsync(declared).AsTask().WaitAsync(bound);
        Task<IOResult> sent = channel.Reverse.WriteAsync(body).AsTask();
        await Assert.ThrowsAsync<PeerConnectionException>(() => read);
        using ReadResult rest = await channel.ReadAsync(body.Length).AsTask().WaitAsync(bound);
        Assert.That(rest.Data.Length, Is.EqualTo(body.Length), "the body is still pending, not buffered by the refused read");
        await sent.WaitAsync(bound);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_session_whose_identify_answer_names_another_peers_key_is_closed_and_never_established([Values] bool nodeDials, CancellationToken token)
    {
        TimeSpan within = BeaconP2P.IdentifyTimeout + TimeSpan.FromSeconds(3);
        await using BeaconP2P node = PeerSessionNodes.Create().P2P;
        await node.StartAsync(token);
        int established = 0;
        node.SessionEstablished += (_, _) => Interlocked.Increment(ref established);
        await using PlainPeer peer = await PlainPeer.StartAsync(static settings => new ForeignKeyIdentifyProtocol(settings), token);

        if (nodeDials)
        {
            Task<ISession> dial = node.DialPeerAsync(peer.Address, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await Task.WhenAny(dial, Task.Delay(within, token)), Is.SameAs(dial), "the dial ended within the identify bound");
                Assert.That(dial.Status, Is.EqualTo(TaskStatus.Faulted), "no session with a misidentified peer is handed back");
            }
        }
        else
        {
            ISession session = await peer.Peer.DialAsync(PeerSessionNodes.LoopbackAddress(node), token).WaitAsync(token);
            // The node completes its side of the upgrade only once the dialer sends on the connection.
            _ = session.DialAsync<PingProtocol>(token);
            await PeerSessionNodes.WaitUntilAsync(() => peer.Peer.Sessions.Count == 0, "the peer's session was left open", token, within);
        }

        await PeerSessionNodes.WaitUntilAsync(() => node.SessionCountForTest == 0, "the misidentified session was left open", token, within);
        Assert.That(Volatile.Read(ref established), Is.Zero, "a misidentified session is never reported as established");
    }

    [TestCase(null, null, ExpectedResult = false, TestName = "Dropped session with no slot")]
    [TestCase(TaskStatus.Canceled, null, ExpectedResult = false, TestName = "Session whose identify failed")]
    [TestCase(TaskStatus.RanToCompletion, null, ExpectedResult = true, TestName = "Identified session")]
    // The session a dial lost is still listed while its identify is pending; handing it back returns a closed, unidentified session.
    [TestCase(TaskStatus.WaitingForActivation, TaskStatus.Canceled, ExpectedResult = false, TestName = "Session still identifying whose identify then fails")]
    [TestCase(TaskStatus.WaitingForActivation, TaskStatus.RanToCompletion, ExpectedResult = true, TestName = "Session still identifying whose identify then completes")]
    public async Task<bool> A_failed_dial_returns_only_a_raced_session_whose_identify_completes(TaskStatus? slotStatus, TaskStatus? laterStatus)
    {
        ISession session = Substitute.For<ISession>();
        ConditionalWeakTable<ISession, TaskCompletionSource<BeaconP2P.SessionInfo>> sessionInfo = [];
        TaskCompletionSource<BeaconP2P.SessionInfo> slot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (slotStatus is { } status)
        {
            Complete(slot, status);
            sessionInfo.Add(session, slot);
        }

        Task<ISession?> raced = BeaconP2P.WhenIdentifiedAsync(sessionInfo, session, CancellationToken.None);
        if (laterStatus is { } later)
        {
            Assert.That(raced.IsCompleted, Is.False, "a session still identifying is not decided before its identify ends");
            Complete(slot, later);
        }

        ISession? result = await raced.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result, Is.Null.Or.SameAs(session));
        return result is not null;

        static void Complete(TaskCompletionSource<BeaconP2P.SessionInfo> slot, TaskStatus status)
        {
            if (status == TaskStatus.Canceled)
                slot.SetCanceled();
            else if (status == TaskStatus.RanToCompletion)
                slot.SetResult(new BeaconP2P.SessionInfo(PeerDirection.Inbound, ServerAgent));
        }
    }

    [Test]
    public async Task Identify_completes_before_publication_and_the_connected_event_uses_its_result([Values] bool isDialer)
    {
        await using BeaconP2P host = PeerSessionNodes.Create().P2P;
        await using LocalPeer peer = CreateBeaconLocalPeer(host);
        TaskCompletionSource<IdentifyResult> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISession session = new UnpublishedSession(answer.Task);
        IdentifyResult expected = new() { PeerId = session.RemotePeerId, AgentVersion = ServerAgent };
        TaskCompletionSource<BeaconP2P.SessionInfo> established = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionEstablished += (connected, info) =>
        {
            if (ReferenceEquals(connected, session)) established.TrySetResult(info);
        };
        Task identifying = IdentifyAsync(peer, session, isDialer);
        try
        {
            Task<BeaconP2P.SessionInfo> pending = host.GetSessionInfoAsync(session, CancellationToken.None);
            Assert.That(pending.IsCompleted, Is.False, "identify must create its slot before the library publishes the candidate");
            answer.SetResult(expected);
            await identifying.WaitAsync(TimeSpan.FromSeconds(2));
            BeaconP2P.SessionInfo identified = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            typeof(BeaconP2P).GetMethod("OnSessionConnected", BindingFlags.Instance | BindingFlags.NonPublic)?
                .Invoke(host, [session]);
            BeaconP2P.SessionInfo published = await established.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(published, Is.EqualTo(identified));
                Assert.That(published.Direction, Is.EqualTo(isDialer ? PeerDirection.Outbound : PeerDirection.Inbound));
                Assert.That(published.Identify, Is.SameAs(expected));
            }
        }
        finally
        {
            answer.TrySetCanceled();
            await identifying.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Closing_an_unpublished_session_releases_its_Identify_waiter()
    {
        await using BeaconP2P host = PeerSessionNodes.Create().P2P;
        await using LocalPeer peer = CreateBeaconLocalPeer(host);
        using CancellationTokenSource closed = new();
        TaskCompletionSource<IdentifyResult> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ISession session = new UnpublishedSession(answer.Task, closed.Token);
        using BeaconP2P.SessionWatch watch = host.WatchSessions(session.RemotePeerId);
        Task identifying = IdentifyAsync(peer, session, isDialer: false);
        try
        {
            Task<BeaconP2P.SessionInfo> pending = host.GetSessionInfoAsync(session, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending.IsCompleted, Is.False);
                Assert.That(watch.Opened, Is.EqualTo(1));
            }

            await closed.CancelAsync();

            Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)),
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("Session closed"));
        }
        finally
        {
            answer.TrySetCanceled();
            await identifying.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Failed_unpublished_identify_candidates_are_not_retained_by_the_host()
    {
        await using BeaconP2P host = PeerSessionNodes.Create().P2P;
        await using LocalPeer peer = CreateBeaconLocalPeer(host);
        WeakReference<ISession> candidate = RejectUnpublishedCandidate(peer);

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        Assert.That(candidate.TryGetTarget(out _), Is.False, "a candidate rejected before Sessions.Add must not require a removal notification for collection");
        GC.KeepAlive(host);
        GC.KeepAlive(peer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ISession> RejectUnpublishedCandidate(LocalPeer peer)
    {
        ISession session = new UnpublishedSession(Task.FromException<IdentifyResult>(new IOException("Identify was refused.")));
        Task identifying = IdentifyAsync(peer, session, isDialer: false);
        Assert.That(() => identifying.GetAwaiter().GetResult(), Throws.TypeOf<IOException>());
        return new(session);
    }

    private static LocalPeer CreateBeaconLocalPeer(BeaconP2P host)
    {
        IServiceProvider services = (IServiceProvider)typeof(BeaconP2P)
            .GetField("_serviceProvider", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
        return (LocalPeer)services.GetRequiredService<IPeerFactory>().Create();
    }

    private static Task IdentifyAsync(LocalPeer peer, ISession session, bool isDialer) =>
        (Task)peer.GetType().GetMethod("ConnectedTo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(peer, [session, isDialer])!;

    private sealed class UnpublishedSession(Task<IdentifyResult> identify, CancellationToken closed = default) : ISession
    {
        public Multiaddress RemoteAddress { get; } = AddressOf(new Identity());
        public Activity? Activity => null;
        public CancellationToken Closed => closed;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task DialAsync<TProtocol>(CancellationToken token = default) where TProtocol : ISessionProtocol =>
            throw new NotSupportedException();
        public Task<TResponse> DialAsync<TProtocol, TResponse>(CancellationToken token = default)
            where TProtocol : ISessionProtocol<TResponse> =>
            typeof(TProtocol) == typeof(IdentifyProtocol)
                ? ((Task<TResponse>)(object)identify).WaitAsync(token)
                : throw new NotSupportedException();
        public Task<TResponse> DialAsync<TProtocol, TRequest, TResponse>(TRequest request, CancellationToken token = default)
            where TProtocol : ISessionProtocol<TRequest, TResponse> => throw new NotSupportedException();
    }

    private static PeerMetadata StoredMetadata(IPeerStore store, PeerId peerId) =>
        store.TryGetPeerInfo(peerId, out PeerMetadata? metadata) ? metadata : throw new InvalidOperationException("The peer has no retained metadata");

    private static async Task<string?> VerifyAndRecord(IdentifyMessage message, Libp2p.Core.State session, IdentifyProtocolSettings settings, BeaconPeerStore peerStore)
    {
        IdentifyResult answer = await ReadIdentify(message, session, settings);
        BeaconP2P.RecordIdentify(peerStore, answer.PeerId, answer, []);
        return answer.AgentVersion;
    }

    private static async Task<IdentifyResult> ReadIdentify(IdentifyMessage message, Libp2p.Core.State state, IdentifyProtocolSettings settings, IPeerStore? store = null)
    {
        Channel channel = new();
        Task<IdentifyResult> read = new IdentifyProtocol(new ProtocolStackSettings(), settings, store).DialAsync(channel, ContextFor(state));
        await channel.Reverse.WriteSizeAndProtobufAsync(message);
        return await read.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static ISessionContext ContextFor(Libp2p.Core.State state)
    {
        ISessionContext context = Substitute.For<ISessionContext>();
        context.State.Returns(state);
        return context;
    }

    private static Multiaddress AddressOf(Identity peer) => Multiaddress.Decode($"/ip4/127.0.0.1/tcp/9000/p2p/{peer.PeerId}");
    private static Libp2p.Core.State SessionWith(Identity remote) => new() { RemoteAddress = AddressOf(remote), RemotePublicKey = remote.PublicKey };

    private static IdentifyMessage AnswerOf(Identity key, Identity? recordSigner, ulong seq, string protocol)
    {
        IdentifyMessage message = new() { AgentVersion = ServerAgent, PublicKey = key.PublicKey.ToByteString() };
        message.Protocols.Add(protocol);
        if (recordSigner is not null)
        {
            message.SignedPeerRecord = SigningHelper.CreateSignedEnvelope(recordSigner, [AddressOf(key)], seq);
        }

        return message;
    }

    [Test]
    public void Agent_version_is_the_client_id_whatever_public_client_id_format_is_configured()
    {
        try
        {
            ProductInfo.InitializePublicClientId("probe/{version}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ProductInfo.PublicClientId, Is.Not.EqualTo(ProductInfo.ClientId), "fixture: the public id differs");
                Assert.That(BeaconP2P.ClientAgentVersion, Is.EqualTo(ProductInfo.ClientId));
            }
        }
        finally
        {
            ProductInfo.InitializePublicClientId(ProductInfo.DefaultPublicClientIdFormat);
        }
    }

    private sealed class ForeignKeyIdentifyProtocol(IProtocolStackSettings settings) : IdentifyProtocol(settings), ISessionListenerProtocol
    {
        public new async Task ListenAsync(IChannel downChannel, ISessionContext context) =>
            await downChannel.WriteSizeAndProtobufAsync(AnswerOf(new Identity(privateKey: null, KeyType.Secp256K1), null, 0, IdentifyProtocolId));
    }

    private sealed class CountingIdentifyProtocol(IProtocolStackSettings settings, Func<Task> beforeAnswer)
        : IdentifyProtocol(settings, new IdentifyProtocolSettings { AgentVersion = ServerAgent }, new PeerStore()), ISessionListenerProtocol
    {
        public new async Task ListenAsync(IChannel downChannel, ISessionContext context)
        {
            await beforeAnswer();
            await base.ListenAsync(downChannel, context);
        }
    }

    private sealed class CountingStackSettings(IProtocolStackSettings inner) : IProtocolStackSettings
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public Dictionary<ProtocolRef, ProtocolRef[]>? Protocols
        {
            get
            {
                Interlocked.Increment(ref _reads);
                return inner.Protocols;
            }
            set => inner.Protocols = value;
        }

        public ProtocolRef[]? TopProtocols
        {
            get => inner.TopProtocols;
            set => inner.TopProtocols = value;
        }
    }
}
