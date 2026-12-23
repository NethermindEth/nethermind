// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.ReqResp;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Network.Libp2p;
using NSubstitute;
using PooledBuffer = Nethermind.Libp2p.Channels.PooledBuffer;
using NUnit.Framework.Constraints;

namespace Nethermind.BeaconChain.Test.P2P;

public class ReqRespLimitsTests
{
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;
    private static readonly TimeSpan ShortTtfbTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ShortRespTimeout = TimeSpan.FromMilliseconds(200);
    private static IResolveConstraint RateLimited => Throws.TypeOf<Eth2ReqRespException>().With.Property(nameof(Eth2ReqRespException.ResponseCode)).EqualTo(ReqRespFraming.ResponseCode.RateLimited);

    [Test]
    public async Task Blocks_by_head_serves_the_requested_ancestry_in_reverse_order()
    {
        (SignedBeaconBlock anchor, Hash256 anchorRoot, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_000, 2_001, 2_003);
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        TestChain.Persist(store, anchor, anchorRoot, chain);
        BeaconBlocksByHeadProtocolV1 protocol = new(Spec, store);
        byte[] request = new byte[40];
        SszRoots.HashTreeRoot(chain[^1].Message!).Bytes.CopyTo(request.AsSpan());
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), 2);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        List<ResponseChunk> chunks = await ReqRespTestChannel.ReadResponseAsync(protocol.ListenAsync, request, timeout.Token);
        Assert.That(chunks.Select(chunk => SignedBeaconBlockCodec.Decode(chunk.Payload, Spec).Slot), Is.EqualTo(new ulong[] { 2_003, 2_001 }));
    }

    // compute_min_epochs_for_block_requests on mainnet: phase0 p2p-interface.md before Gloas, EIP-8061 from Gloas on.
    [TestCase(false, 33_024UL, 0UL, new ulong[] { 2_033, 2_001 })]
    [TestCase(false, 33_024UL, 1UL, new ulong[] { 2_033 })]
    [TestCase(true, 14_299UL, 0UL, new ulong[] { 2_033, 2_001 })]
    [TestCase(true, 14_299UL, 1UL, new ulong[] { 2_033 })]
    public async Task Blocks_by_head_serves_ancestors_back_to_the_floor_of_the_fork_at_the_current_epoch(bool gloas, ulong servedEpochs, ulong epochsPastFloor, ulong[] expectedSlots)
    {
        // Gloas from the epoch after the blocks, which keep their Fulu shape.
        BeaconChainSpec spec = gloas ? Spec with { GloasForkEpoch = Spec.GetEpoch(2_033) + 1 } : Spec;
        (SignedBeaconBlock anchor, Hash256 anchorRoot, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_000, 2_001, 2_033);
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        TestChain.Persist(store, anchor, anchorRoot, chain);
        ManualTimestamper time = new(DateTimeOffset.FromUnixTimeSeconds((long)spec.GenesisTime).UtcDateTime);
        time.Add(TimeSpan.FromSeconds((spec.GetEpoch(2_001) + servedEpochs + epochsPastFloor) * spec.SlotsPerEpoch * spec.SecondsPerSlot));
        BeaconBlocksByHeadProtocolV1 protocol = new(spec, store, new SlotClock(spec, time));
        byte[] request = new byte[40];
        SszRoots.HashTreeRoot(chain[^1].Message!).Bytes.CopyTo(request.AsSpan());
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), 2);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

        List<ResponseChunk> chunks = await ReqRespTestChannel.ReadResponseAsync(protocol.ListenAsync, request, timeout.Token);

        ulong[] served = [.. chunks.Select(chunk => SignedBeaconBlockCodec.Decode(chunk.Payload, Spec).Slot)];
        Assert.That(served, Is.EqualTo(expectedSlots), "every block of the epoch range clients must serve is walked, and none older");
    }

    [Test]
    public async Task Admission_refusal_is_an_error_chunk_not_an_empty_response()
    {
        InvalidDecoderProtocol protocol = new();
        ISessionContext context = NewPeerContext();
        await using IAsyncDisposable? first = protocol.Enter(context);
        await using IAsyncDisposable? second = protocol.Enter(context);
        Channel channel = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        Task listener = protocol.ListenAsync(channel.Reverse, context);
        ResponseChunk? chunk = await ReqRespFraming.ReadResponseChunkAsync(new ChannelStreamAdapter(channel), 0, 1024, timeout.Token);
        await listener.WaitAsync(timeout.Token);
        Assert.That(chunk?.Result, Is.EqualTo(139));
    }

    [Test]
    public void Request_volume_is_bounded_per_peer_and_across_the_peer_set()
    {
        TestReqRespProtocol protocol = new() { MaxPeerCount = 8 };
        ISessionContext first = NewPeerContext();
        protocol.Charge(first, 128);
        Assert.Throws<Eth2ReqRespException>(() => protocol.Charge(first, 128));
        for (int i = 0; i < 7; i++) protocol.Charge(NewPeerContext(), 128);
        Assert.Throws<Eth2ReqRespException>(() => protocol.Charge(NewPeerContext(), 128));
    }

    [Test]
    public void Honest_peers_still_get_blocks_when_fewer_than_the_peer_ceiling_exhaust_their_own_quota()
    {
        TestReqRespProtocol protocol = new() { MaxPeerCount = 80, QuotaTime = new FixedTime() };
        for (int i = 0; i < 8; i++) protocol.Charge(NewPeerContext(), 128);
        Assert.DoesNotThrow(() => protocol.Charge(NewPeerContext(), 128), "eight peers at their cap must not starve a ninth");
    }

    [Test]
    public void Unadmitted_fresh_identities_do_not_drain_the_data_budget_of_an_admitted_peer()
    {
        ISessionContext admitted = NewPeerContext();
        PeerId admittedId = admitted.State.RemotePeerId!;
        TestReqRespProtocol protocol = new() { MaxPeerCount = 80, QuotaTime = new FixedTime(), IsAdmitted = peer => peer == admittedId };
        for (int i = 0; i < 100; i++)
        {
            Assert.That(() => protocol.Charge(NewPeerContext(), 128), Throws.TypeOf<Eth2ReqRespException>().With.Property(nameof(Eth2ReqRespException.ResponseCode)).EqualTo(139));
        }

        Assert.DoesNotThrow(() => protocol.Charge(admitted, 128), "a hundred identities that were never admitted must not spend the global budget of eighty peers");
    }

    [TestCase("/ip4/10.0.0.1", "/ip4/10.0.0.1", true)]
    [TestCase("/ip4/10.0.0.1", "/ip4/10.0.0.2", false)]
    [TestCase("/ip6/2001:db8::1", "/ip6/2001:db8::2", true, TestName = "Fresh_identities_share_the_budget_of_their_IPv6_64")]
    [TestCase("/ip6/2001:db8::1", "/ip6/2001:db8:0:1::1", false, TestName = "Fresh_identities_from_another_IPv6_64_keep_their_own_budget")]
    public void Fresh_identities_from_one_host_do_not_mint_new_budget(string churningHost, string otherHost, bool sameHost)
    {
        TestReqRespProtocol protocol = new() { MaxPeerCount = 80, QuotaTime = new FixedTime() };
        for (int i = 0; i < ReqRespProtocolBase.PeersPerHost; i++)
        {
            Assert.DoesNotThrow(() => protocol.Charge(NewPeerContext(churningHost), 128), "honest nodes behind one address each get a peer's budget until the host budget is spent");
        }

        for (int i = 0; i < 100; i++)
        {
            Assert.That(() => protocol.Charge(NewPeerContext(churningHost), 128), RateLimited, "a fresh key from the same host draws on the budget that host already spent");
        }

        if (sameHost) Assert.That(() => protocol.Charge(NewPeerContext(otherHost), 128), RateLimited);
        else Assert.DoesNotThrow(() => protocol.Charge(NewPeerContext(otherHost), 128), "a hundred fresh keys from one host must not spend the global budget of eighty peers");
    }

    [Test]
    public void Sessions_without_a_peer_id_share_one_quota()
    {
        TestReqRespProtocol protocol = new() { QuotaTime = new FixedTime() };
        protocol.Charge(ReqRespTestChannel.Context(), 128);
        Assert.Throws<Eth2ReqRespException>(() => protocol.Charge(ReqRespTestChannel.Context(), 128));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Control_requests_from_many_peers_do_not_starve_another_peer(CancellationToken token)
    {
        Eth2PingProtocol protocol = new(new LocalMetadataSource()) { QuotaTime = new FixedTime() };
        for (int peer = 0; peer < 52; peer++)
        {
            ISessionContext context = NewPeerContext();
            for (int i = 0; i < 5; i++)
            {
                Assert.That(await PingAsync(protocol, context, token), Is.EqualTo(0));
            }
        }

        Assert.That(await PingAsync(protocol, NewPeerContext(), token), Is.EqualTo(0), "a new peer's first ping must be served after 260 requests from other peers");
    }

    [Test]
    [CancelAfter(10000)]
    public async Task A_rate_limited_request_waits_for_refill_without_an_error_chunk([Values] bool blocksByHead, CancellationToken token)
    {
        RefillTime time = new();
        string id;
        Func<Task<byte?>> send;
        int servedBeforeTheLimit;
        if (blocksByHead)
        {
            BeaconBlocksByHeadProtocolV1 protocol = new(Spec, BeaconTestServices.CreateBeaconChainStore()) { QuotaTime = time };
            byte[] request = new byte[40];
            BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), 128);
            (id, servedBeforeTheLimit) = (protocol.Id, 1);
            send = async () => await ReqRespTestChannel.ReadResponseAsync(protocol.ListenAsync, request, token) is [ResponseChunk chunk] ? chunk.Result : null;
        }
        else
        {
            Eth2PingProtocol protocol = new(new LocalMetadataSource()) { QuotaTime = time };
            ISessionContext context = NewPeerContext();
            (id, servedBeforeTheLimit) = (protocol.Id, 32);
            send = () => PingAsync(protocol, context, token);
        }

        for (int i = 0; i < servedBeforeTheLimit; i++) await send();
        long invalidBefore = FailureCount(id, ReqRespFailureReason.InvalidMessage);
        long limitBefore = FailureCount(id, ReqRespFailureReason.LimitExceeded);
        Task<byte?> waiting = send();
        Action refill = await time.Waiting.Task.WaitAsync(token);
        Assert.That(waiting.IsCompleted, Is.False);
        refill();
        byte? result = await waiting;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result, blocksByHead ? Is.Null : Is.EqualTo(ReqRespFraming.ResponseCode.Success));
        Assert.That(FailureCount(id, ReqRespFailureReason.InvalidMessage) - invalidBefore, Is.Zero, "a request over budget is well formed");
        Assert.That(FailureCount(id, ReqRespFailureReason.LimitExceeded) - limitBefore, Is.Zero, "waiting is not an error");
    }

    private static async Task<byte?> PingAsync(Eth2PingProtocol protocol, ISessionContext context, CancellationToken token)
    {
        Channel channel = new();
        Task listening = protocol.ListenAsync(channel.Reverse, context);
        Stream stream = new ChannelStreamAdapter(channel);
        await ReqRespFraming.WriteRequestAsync(stream, Eth2PingProtocol.EncodeUint64(0), token);
        await channel.WriteEofAsync(token);
        ResponseChunk? chunk = await ReqRespFraming.ReadResponseChunkAsync(stream, 0, 1024, token);
        await listening.WaitAsync(token);
        return chunk?.Result;
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Rejected_requests_end_the_response_before_waiting_for_transport_closure([Values] bool emptyRequest, [Values] bool attributed, [Values] bool closeRequester, CancellationToken token)
    {
        Channel channel = new();
        TestReqRespProtocol protocol = new() { WatchLingerAfterServed = closeRequester ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(50) };
        ISessionContext context = attributed ? NewPeerContext() : ReqRespTestChannel.Context();
        Task<IOResult> writing = channel.WriteAsync(emptyRequest ? new byte[] { 1, 9 } : new byte[] { 2, 9 }, token).AsTask();
        Task serving = protocol.ServeRejectedAsync(new ChannelStreamAdapter(channel.Reverse), context, emptyRequest, token);

        using ReadResult response = await channel.ReadAsync(1, ReadBlockingMode.WaitAll, token);
        using ReadResult eof = await channel.ReadAsync(1, ReadBlockingMode.WaitAny, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Result, Is.EqualTo(IOResult.Ok));
            Assert.That(response.Data.ToArray(), Is.EqualTo(new byte[] { 42 }));
            Assert.That(eof.Result, Is.EqualTo(IOResult.Ended));
            if (closeRequester)
            {
                Assert.That(serving.IsCompleted, Is.False, "response completion precedes listener teardown");
            }
            Assert.That(writing.IsCompleted, Is.False, "rejection must not drain the remaining invalid bytes");
        }

        await using IAsyncDisposable? first = protocol.TryEnter(context, TestReqRespProtocol.ProtocolId);
        IAsyncDisposable? second;
        while ((second = protocol.TryEnter(context, TestReqRespProtocol.ProtocolId)) is null)
            await Task.Delay(1, token);
        await using IAsyncDisposable secondSlot = second;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Not.Null, "completed response releases admission while lingering");
            Assert.That(second, Is.Not.Null);
            Assert.That(protocol.TryEnter(context, TestReqRespProtocol.ProtocolId), Is.Null, "admission remains bounded");
        }
        if (closeRequester)
        {
            await channel.CloseAsync();
        }
        await serving.WaitAsync(token);
        await channel.CloseAsync();
        await writing.WaitAsync(token);
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Rejected_request_closure_waits_are_bounded_and_release_their_linger_slots([Values] bool attributed, CancellationToken token)
    {
        TestReqRespProtocol protocol = new();
        ISessionContext context = attributed ? NewPeerContext() : ReqRespTestChannel.Context();
        List<Channel> channels = [];
        List<Task> serving = [];
        List<Task<IOResult>> writing = [];
        try
        {
            for (int i = 0; i < 8; i++)
            {
                Channel channel = new();
                channels.Add(channel);
                writing.Add(channel.WriteAsync(new byte[] { 2, 9 }, token).AsTask());
                Task listener = protocol.ServeRejectedAsync(new ChannelStreamAdapter(channel.Reverse), context, false, token);
                serving.Add(listener);
                using ReadResult response = await channel.ReadAsync(1, ReadBlockingMode.WaitAll, token);
                using ReadResult eof = await channel.ReadAsync(1, ReadBlockingMode.WaitAny, token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.Result, Is.EqualTo(IOResult.Ok));
                    Assert.That(eof.Result, Is.EqualTo(IOResult.Ended));
                }
                if (i == 6)
                {
                    await listener.WaitAsync(token);
                    Assert.That(serving.Take(6).All(static task => !task.IsCompleted), Is.True, "six completed requests may linger");
                    await channels[0].CloseAsync();
                    await serving[0].WaitAsync(token);
                }
                else
                {
                    Assert.That(listener.IsCompleted, Is.False, "released linger slot can be reused");
                }
            }
        }
        finally
        {
            foreach (Channel channel in channels)
            {
                await channel.CloseAsync();
            }
            await Task.WhenAll(serving).WaitAsync(token);
            await Task.WhenAll(writing).WaitAsync(token);
        }
    }

    [Test]
    public void Production_timeouts_follow_local_policy_and_are_unaffected_by_test_overrides()
    {
        TestReqRespProtocol shortened = new() { TtfbTimeout = ShortTtfbTimeout, RespTimeout = ShortRespTimeout };
        TestReqRespProtocol production = new();

        // ethereum/consensus-specs p2p-interface Configuration defines TTFB_TIMEOUT and RESP_TIMEOUT.
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(production.TtfbTimeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
        Assert.That(production.RespTimeout, Is.EqualTo(TimeSpan.FromSeconds(10)));
        Assert.That(shortened.TtfbTimeout, Is.EqualTo(ShortTtfbTimeout));
        Assert.That(shortened.RespTimeout, Is.EqualTo(ShortRespTimeout));
    }

    [Test]
    public async Task Metrics_single_response_failures_are_counted_once(
        [Range(0, 2)] int protocolKind, [Range(0, 6)] int failure)
    {
        LocalMetadataSource source = new();
        Eth2PingProtocol ping = new(source);
        MetaDataProtocolV3 meta = new(source);
        InvalidDecoderProtocol invalidDecoder = new();
        RequestTiming timing = new();
        byte[] request = timing.Track(new byte[sizeof(ulong)]);
        string id = protocolKind switch { 0 => ping.Id, 1 => meta.Id, _ => invalidDecoder.Id };
        // A clean close before any byte is a session ending, not a failed response, so it records nothing.
        // A failed channel read (5) or half-close (6) is still a failed request, so it is counted.
        ReqRespFailureReason? reason = failure switch
        {
            0 => ReqRespFailureReason.Timeout,
            3 => ReqRespFailureReason.PeerError,
            4 => null,
            5 or 6 => ReqRespFailureReason.Transport,
            _ => ReqRespFailureReason.InvalidMessage,
        };
        ReqRespFailureReason[] counted = [ReqRespFailureReason.Timeout, ReqRespFailureReason.PeerError, ReqRespFailureReason.InvalidMessage, ReqRespFailureReason.Transport];
        long[] before = Array.ConvertAll(counted, r => FailureCount(id, r));
        using MemoryStream input = new();
        if (failure == 1)
        {
            input.WriteByte(ReqRespFraming.ResponseCode.Success);
        }
        else if (failure == 2)
        {
            await ReqRespFraming.WriteResponseChunkAsync(input, ReqRespFraming.ResponseCode.Success, default, new byte[1], default);
        }
        else if (failure == 3)
        {
            await ReqRespFraming.WriteErrorChunkAsync(input, ReqRespFraming.ResponseCode.InvalidRequest, "refused", default);
        }

        input.Position = 0;
        IChannel channel = Substitute.For<IChannel>();
        channel.WriteAsync(Arg.Any<PooledBuffer>(), Arg.Any<int>(), Arg.Is(0), Arg.Any<CancellationToken>()).Returns(new ValueTask<IOResult>(IOResult.Ok));
        channel.WriteEofAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<IOResult>(failure == 6 ? IOResult.InternalError : IOResult.Ok));
        channel.ReadAsync(Arg.Any<int>(), Arg.Any<ReadBlockingMode>(), Arg.Any<CancellationToken>())
            .Returns(call => ReadAsync(call.ArgAt<int>(0)));
        ISessionContext context = ReqRespTestChannel.Context();
        Task Dial() => protocolKind switch
        {
            0 => ping.DialAsync(channel, context, new(0)),
            1 => meta.DialAsync(channel, context, new(0)),
            _ => invalidDecoder.DialAsync(channel, context, request),
        };
        if (failure == 0)
        {
            await Assert.CatchAsync<OperationCanceledException>(Dial);
        }
        else if (failure is 5 or 6)
        {
            await Assert.CatchAsync<IOException>(Dial);
        }
        else if (protocolKind == 1 && failure == 2)
        {
            await Assert.ThrowsAsync<Eth2ReqRespException>(Dial);
        }
        else
        {
            await Assert.CatchAsync(Dial);
        }

        if (protocolKind == 2)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(timing.Chunks, Is.EqualTo(failure is 2 or 3 ? 1 : 0));
                Assert.That(timing.Settled().IsCompletedSuccessfully, Is.True);
            }
        }

        Assert.That(Array.ConvertAll(counted, r => FailureCount(id, r)),
            Is.EqualTo(before.Select((count, i) => count + (counted[i] == reason ? 1 : 0))));

        ValueTask<ReadResult> ReadAsync(int length)
        {
            if (failure == 0) throw new OperationCanceledException();
            if (failure == 5) return new ValueTask<ReadResult>(new ReadResult { Result = IOResult.InternalError });
            byte[] bytes = new byte[length];
            int count = input.Read(bytes);
            return ValueTask.FromResult(count == 0 ? ReadResult.Ended : ReadResult.Ok(bytes.AsMemory(0, count)));
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Light_client_response_size_limit_includes_the_maximum([Values] bool exceeds, CancellationToken token)
    {
        const int Maximum = 256 * 1024;
        byte[] payload = new byte[exceeds ? Maximum + 1 : Maximum];
        using MemoryStream framed = new();
        await ReqRespFraming.WriteResponseChunkAsync(framed, ReqRespFraming.ResponseCode.Success, ForkDigest.Compute(Spec, 0).ToArray(), payload, token);
        ReadOnlyMemory<byte> response = framed.GetBuffer().AsMemory(0, (int)framed.Length);
        IChannel channel = Substitute.For<IChannel>();
        channel.WriteEofAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<IOResult>(IOResult.Ok));
        channel.ReadAsync(Arg.Any<int>(), Arg.Any<ReadBlockingMode>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int length = Math.Min(response.Length, call.ArgAt<int>(0));
                ReadResult read = new()
                {
                    Result = length == 0 ? IOResult.Ended : IOResult.Ok,
                    Data = response[..length],
                };
                response = response[length..];
                return new ValueTask<ReadResult>(read);
            });
        LightClientSizeProbe protocol = new();

        if (exceeds)
            Assert.That(async () => await protocol.DialAsync(channel, ReqRespTestChannel.Context(), new(0)),
                Throws.TypeOf<Eth2ReqRespException>().With.Message.StartsWith("Invalid payload length"));
        else
            Assert.That(await protocol.DialAsync(channel, ReqRespTestChannel.Context(), new(0)), Is.EqualTo(Maximum));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Light_client_classifies_an_aborted_read_at_its_response_deadline_as_a_timeout([Values] bool deadlineExpired, CancellationToken token)
    {
        IChannel channel = AbortingChannel(deadlineExpired);
        LightClientSizeProbe protocol = new() { TtfbTimeout = ShortTtfbTimeout, RespTimeout = ShortRespTimeout };
        ISessionContext context = ReqRespTestChannel.Context();
        context.Token.Returns(token);

        Assert.That(async () => await protocol.DialAsync(channel, context, new(0)), deadlineExpired
            ? Throws.TypeOf<ReqRespTimeoutException>().With.InnerException.TypeOf<IOException>()
            : Throws.TypeOf<IOException>());
    }

    private static IChannel AbortingChannel(bool deadlineExpired)
    {
        IChannel channel = Substitute.For<IChannel>();
        channel.WriteEofAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<IOResult>(IOResult.Ok));
        channel.ReadAsync(Arg.Any<int>(), Arg.Any<ReadBlockingMode>(), Arg.Any<CancellationToken>())
            .Returns(call => AbortAsync(call.Arg<CancellationToken>()));
        return channel;

        async ValueTask<ReadResult> AbortAsync(CancellationToken deadline)
        {
            if (deadlineExpired)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, deadline).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            return ReadResult.Aborted;
        }
    }

    private sealed class LightClientSizeProbe() : LightClientProtocol<Uint64Request, int>(ReqRespLimitsTests.Spec)
    {
        public override string Id => "/test/light-client-response-size/1";
        protected override bool HasRequestBody => false;
        protected override int MaxRequestSize => 0;
        protected override byte[] EncodeRequest(Uint64Request request) => [];
        protected override int DecodeResponse(byte[] ssz) => ssz.Length;
        protected override ulong ResponseSlot(int response) => 0;
    }

    private sealed class InvalidDecoderProtocol : SingleChunkProtocol<byte[], ulong>
    {
        public IAsyncDisposable? Enter(ISessionContext context) => TryEnterInbound(context, Id);
        public override string Id => "/test/invalid-decoder/1";
        protected override int MaxRequestSize => sizeof(ulong);
        protected override int MaxResponseSize => sizeof(ulong);
        protected override byte[] EncodeRequest(byte[] request) => request;
        protected override byte[] DecodeRequest(byte[] ssz) => ssz;
        protected override byte[] EncodeResponse(ulong response) => Eth2PingProtocol.EncodeUint64(response);
        protected override ulong DecodeResponse(byte[] ssz) => throw new FormatException("Malformed response");
        protected override ulong HandleRequest(byte[] request) => 0;
    }

    [Test]
    public async Task Metrics_truncated_block_framing_records_one_invalid_message()
    {
        TestBlocksProtocol protocol = new(Spec);
        using MemoryStream input = new(new byte[] { ReqRespFraming.ResponseCode.Success });
        long before = FailureCount(TestBlocksProtocol.ProtocolId, ReqRespFailureReason.InvalidMessage);
        await Assert.ThrowsAsync<Eth2ReqRespException>(() => protocol.ReadBlocksAsync(input, 1));
        Assert.That(FailureCount(TestBlocksProtocol.ProtocolId, ReqRespFailureReason.InvalidMessage), Is.EqualTo(before + 1));
    }

    [Test]
    public async Task Concurrent_inbound_requests_beyond_the_cap_are_refused()
    {
        TestReqRespProtocol protocol = new();
        ISessionContext peerA = NewPeerContext();

        long before = FailureCount(TestReqRespProtocol.ProtocolId, ReqRespFailureReason.LimitExceeded);

        IAsyncDisposable? slot1 = protocol.TryEnter(peerA, TestReqRespProtocol.ProtocolId);
        IAsyncDisposable? slot2 = protocol.TryEnter(peerA, TestReqRespProtocol.ProtocolId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slot1, Is.Not.Null, "first concurrent request admitted");
            Assert.That(slot2, Is.Not.Null, "second concurrent request admitted (at the cap)");
        }

        // A breakage that removed the cap (e.g. always returning a slot) would let this pass too,
        // so the sibling assert below on FailureCount is what actually pins the cap at 2.
        IAsyncDisposable? slot3 = protocol.TryEnter(peerA, TestReqRespProtocol.ProtocolId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slot3, Is.Null, "third concurrent request from the same peer refused");
            Assert.That(FailureCount(TestReqRespProtocol.ProtocolId, ReqRespFailureReason.LimitExceeded), Is.EqualTo(before + 1), "limit violation recorded");
        }

        ISessionContext peerB = NewPeerContext();
        IAsyncDisposable? otherPeerSlot = protocol.TryEnter(peerB, TestReqRespProtocol.ProtocolId);
        Assert.That(otherPeerSlot, Is.Not.Null, "a different peer is not affected by peer A's cap");

        await slot1!.DisposeAsync();
        IAsyncDisposable? slot4 = protocol.TryEnter(peerA, TestReqRespProtocol.ProtocolId);
        Assert.That(slot4, Is.Not.Null, "releasing a slot allows another request to be admitted");

        await slot2!.DisposeAsync();
        await slot4!.DisposeAsync();
        await otherPeerSlot!.DisposeAsync();
    }

    [Test]
    public async Task Response_exceeding_the_chunk_limit_is_rejected_before_consuming_all_input()
    {
        const int maxBlocks = 3;
        TestBlocksProtocol protocol = new(Spec);
        (_, _, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(1_000, 1_001, 1_002, 1_003, 1_004, 1_005);
        using MemoryStream wire = new();
        foreach (SignedBeaconBlock block in chain)
        {
            await WriteBlockChunkAsync(wire, block);
        }

        await ReqRespTestChannel.AssertChunkLimitAsync(wire, maxBlocks, exceeds: true,
            () => protocol.ReadBlocksAsync(wire, maxBlocks),
            () => FailureCount(TestBlocksProtocol.ProtocolId, ReqRespFailureReason.LimitExceeded));
    }

    public enum RangeReplyFault
    {
        TooManyChunks,
        Truncated,
        OutOfRange,
    }

    [TestCase(RangeReplyFault.TooManyChunks, TestName = "Range_request_caps_chunks_at_count_before_validating_slots")]
    [TestCase(RangeReplyFault.Truncated, TestName = "A range reply cut short hands over the blocks read before the cut")]
    [TestCase(RangeReplyFault.OutOfRange, TestName = "A range reply block outside the requested range is not handed over")]
    [CancelAfter(60_000)]
    public async Task Range_reply_checks_chunks_before_handing_them_over(RangeReplyFault fault, CancellationToken token)
    {
        Channel channel = new();
        BeaconBlocksByRangeProtocolV2 protocol = new(Spec, null!);
        byte[] response = fault == RangeReplyFault.TooManyChunks
            ? await EncodeRangeResponseAsync(4)
            : [.. await EncodeRangeResponseAsync(1), ReqRespFraming.ResponseCode.Success];
        Task reply = ReplyRangeAsync(channel.Reverse, response, token);
        List<ulong> handed = [];
        long limitsBefore = fault == RangeReplyFault.TooManyChunks ? FailureCount(protocol.Id, ReqRespFailureReason.LimitExceeded) : 0;
        long invalidBefore = fault == RangeReplyFault.TooManyChunks ? FailureCount(protocol.Id, ReqRespFailureReason.InvalidMessage) : 0;
        try
        {
            BeaconBlocksByRangeRequest request = new() { StartSlot = fault == RangeReplyFault.OutOfRange ? 3_001UL : 3_000UL, Count = 2, Step = 1 };
            BeaconBlocksByRangeDial dial = fault == RangeReplyFault.TooManyChunks ? new(request) : new(request, block => handed.Add(block.Slot));
            Eth2ReqRespException rejected = (await Assert.ThrowsAsync<Eth2ReqRespException>(() => protocol.DialAsync(channel, ReqRespTestChannel.Context(), dial).WaitAsync(token)))!;
            using (Assert.EnterMultipleScope())
            {
                if (fault == RangeReplyFault.TooManyChunks)
                {
                    Assert.That(rejected.Message, Is.EqualTo("Peer responded with more than the requested 2 blocks"));
                    Assert.That(FailureCount(protocol.Id, ReqRespFailureReason.LimitExceeded), Is.EqualTo(limitsBefore + 1));
                    Assert.That(FailureCount(protocol.Id, ReqRespFailureReason.InvalidMessage), Is.EqualTo(invalidBefore));
                }
                else
                {
                    bool outside = fault == RangeReplyFault.OutOfRange;
                    Assert.That(rejected.Message, outside ? Does.StartWith("Block slot 3000 outside the requested range") : Does.StartWith("Truncated"));
                    Assert.That(handed, Is.EqualTo(outside ? Array.Empty<ulong>() : new[] { 3_000UL }));
                }
            }
        }
        finally
        {
            try
            {
                using ReadResult buffered = await channel.ReadAsync(0, ReadBlockingMode.DoNotWait, token);
                await reply.WaitAsync(token);
            }
            finally
            {
                await channel.CloseAsync().AsTask().WaitAsync(token);
            }
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Range_request_exceeding_count_closes_the_channel_while_the_responder_remains_open(CancellationToken token)
    {
        byte[] response = await EncodeRangeResponseAsync(3);
        RangeResponder responder = new(response, token);
        await using ServiceProvider serverServices = new ServiceCollection()
            .AddSingleton(responder)
            .AddLibp2p(static builder => builder.AddProtocol<RangeResponder>())
            .BuildServiceProvider();
        await using ServiceProvider clientServices = new ServiceCollection()
            .AddSingleton<RangeRequester>()
            .AddLibp2p(static builder => builder.AddProtocol<RangeRequester>())
            .BuildServiceProvider();
        await using ILocalPeer server = serverServices.GetRequiredService<IPeerFactory>().Create(new Identity(privateKey: null, KeyType.Secp256K1));
        await using ILocalPeer client = clientServices.GetRequiredService<IPeerFactory>().Create(new Identity(privateKey: null, KeyType.Secp256K1));
        await server.StartListenAsync([Multiaddress.Decode("/ip4/127.0.0.1/tcp/0")], token);
        ISession session = await client.DialAsync(server.ListenAddresses[0], token).WaitAsync(token);
        RangeRequester requester = clientServices.GetRequiredService<RangeRequester>();
        long limitsBefore = FailureCount(requester.Id, ReqRespFailureReason.LimitExceeded);
        long invalidBefore = FailureCount(requester.Id, ReqRespFailureReason.InvalidMessage);
        try
        {
            Task<IReadOnlyList<ForkedSignedBeaconBlock>> request = session.DialAsync<RangeRequester, BeaconBlocksByRangeRequest, IReadOnlyList<ForkedSignedBeaconBlock>>(
                new BeaconBlocksByRangeRequest { StartSlot = 3_000, Count = 2, Step = 1 }, token);
            Exception failure = (await Assert.CatchAsync(() => request.WaitAsync(token)))!;
            Eth2ReqRespException rejected = (failure as AggregateException)?.InnerExceptions.OfType<Eth2ReqRespException>().Single() ?? (Eth2ReqRespException)failure;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rejected.Message, Is.EqualTo("Peer responded with more than the requested 2 blocks"));
                Assert.That(FailureCount(requester.Id, ReqRespFailureReason.LimitExceeded), Is.EqualTo(limitsBefore + 1));
                Assert.That(FailureCount(requester.Id, ReqRespFailureReason.InvalidMessage), Is.EqualTo(invalidBefore));
            }

            await WaitForClosureAsync(requester.Channel!).WaitAsync(token);
            using ReadResult afterRejection = await requester.Channel!.ReadAsync(1, ReadBlockingMode.DoNotWait, token);
            Assert.That(afterRejection.Result, Is.EqualTo(IOResult.Aborted), "the requester closed its read side while the responder remained open");
        }
        finally
        {
            responder.Release.TrySetResult();
        }
    }

    [Test]
    public async Task Read_response_chunk_abandons_a_stream_that_stalls_past_the_caller_deadline()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(20));
        using DrippingStream stream = new([[]], Timeout.InfiniteTimeSpan);

        Stopwatch stopwatch = Stopwatch.StartNew();
        await
                // A caller-supplied token that is never honored would hang this call forever instead of
                // throwing quickly, so this pins that ReadResponseChunkAsync actually observes it.
                Assert.CatchAsync<OperationCanceledException>(() => ReqRespFraming.ReadResponseChunkAsync(stream, 0, 8, cts.Token));
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "abandoned promptly rather than hanging");
    }

    [Test]
    public async Task Overall_deadline_abandons_a_streamed_response_that_drip_feeds_chunks_forever()
    {
        // Each inter-chunk gap (20 ms) is comfortably under the per-chunk RESP_TIMEOUT (10 s), so a
        // peer re-arming that per-chunk timer by trickling one valid block every 20 ms would never
        // trip it. Only a ceiling on the whole exchange (here shortened to 80 ms for the test) can
        // stop it; if StartBoundedTimeout stopped linking that ceiling in, this would instead read
        // all 10 blocks and return normally within the run.
        const int blockCount = 10;
        TestBlocksProtocol protocol = new(Spec);
        List<byte[]> wireChunks = await EncodeBlockChunksAsync(blockCount);

        using DrippingStream stream = new(wireChunks, TimeSpan.FromMilliseconds(20));
        long before = FailureCount(TestBlocksProtocol.ProtocolId, ReqRespFailureReason.Timeout);

        ReqRespTimeoutException? cut = await Assert.ThrowsAsync<ReqRespTimeoutException>(() =>
            protocol.ReadBlocksAsync(stream, blockCount, TimeSpan.FromMilliseconds(80)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FailureCount(TestBlocksProtocol.ProtocolId, ReqRespFailureReason.Timeout), Is.EqualTo(before + 1), "timeout recorded");
            Assert.That(cut!.Message, Does.Match(@"^timed out after 0\.1 s, the bound for the whole response, with \d chunks read$"));
        }
    }

    [TestCase(1, 1_000, "timed out after 0.7 s waiting for the first chunk")]
    [TestCase(2, 400, "timed out after 0.2 s reading chunk 2")]
    [CancelAfter(60_000)]
    public async Task A_read_cut_by_a_chunk_bound_names_that_bound(int blocks, int delayBeforeEachChunkMs, string expected)
    {
        TestBlocksProtocol protocol = new(Spec) { TtfbTimeout = ShortTtfbTimeout, RespTimeout = ShortRespTimeout };
        List<byte[]> wireChunks = await EncodeBlockChunksAsync(blocks);

        await using DrippingStream response = new(wireChunks, TimeSpan.FromMilliseconds(delayBeforeEachChunkMs));

        ReqRespTimeoutException? cut = await Assert.ThrowsAsync<ReqRespTimeoutException>(() => protocol.ReadBlocksAsync(response, blocks));

        Assert.That(cut!.Message, Is.EqualTo(expected));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_request_the_peer_never_reads_times_out_naming_the_write()
    {
        BeaconBlocksByRootProtocolV2 protocol = new(Spec, BeaconTestServices.CreateBeaconChainStore()) { RespTimeout = ShortRespTimeout };

        ReqRespTimeoutException? cut = await Assert.ThrowsAsync<ReqRespTimeoutException>(() => protocol.DialAsync(new Channel(), NewPeerContext(), [Hash256.Zero]));

        Assert.That(cut!.Message, Is.EqualTo("timed out after 0.2 s writing the request"));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task A_single_chunk_request_never_answered_times_out_naming_the_response([Values] bool metadata)
    {
        Eth2PingProtocol protocol = new(new LocalMetadataSource()) { TtfbTimeout = ShortTtfbTimeout, RespTimeout = ShortRespTimeout };
        MetaDataProtocolV3 metadataProtocol = new(new LocalMetadataSource()) { TtfbTimeout = ShortTtfbTimeout, RespTimeout = ShortRespTimeout };
        Channel channel = new();
        Task drain = Task.Run(async () =>
        {
            await foreach (ReadResult _ in channel.Reverse.ReadAllAsync())
            {
            }
        });

        string id = metadata ? metadataProtocol.Id : protocol.Id;
        long before = FailureCount(id, ReqRespFailureReason.Timeout);
        ReqRespTimeoutException? cut = await Assert.ThrowsAsync<ReqRespTimeoutException>(() => metadata
            ? metadataProtocol.DialAsync(channel, NewPeerContext(), new(0))
            : protocol.DialAsync(channel, NewPeerContext(), new(7)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut!.Message, Is.EqualTo("timed out after 0.7 s waiting for the response"));
            Assert.That(FailureCount(id, ReqRespFailureReason.Timeout), Is.EqualTo(before + 1));
        }
        await channel.CloseAsync();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public enum InvocationProtocol { Ping, Blocks, LightClient }

    [Test]
    [CancelAfter(10_000)]
    public async Task Invocation_cancellation_stops_an_active_request_without_counting_a_protocol_timeout(
        [Values] InvocationProtocol kind, [Values] bool sessionTokenFallback, CancellationToken token)
    {
        using CancellationTokenSource stopped = new();
        ISessionContext context = ReqRespTestChannel.Context();
        if (sessionTokenFallback) context.Token.Returns(stopped.Token);
        else context.UpgradeOptions.Returns(new UpgradeOptions { CancellationToken = stopped.Token });
        Channel channel = new();
        Eth2PingProtocol ping = new(new LocalMetadataSource());
        BeaconBlocksByRootProtocolV2 blocks = new(Spec, BeaconTestServices.CreateBeaconChainStore());
        LightClientSizeProbe lightClient = new();
        string id = kind switch
        {
            InvocationProtocol.Ping => ping.Id,
            InvocationProtocol.Blocks => blocks.Id,
            _ => lightClient.Id,
        };
        long beforeTimeouts = FailureCount(id, ReqRespFailureReason.Timeout);
        Task dial = kind switch
        {
            InvocationProtocol.Ping => ping.DialAsync(channel, context, new(7)),
            InvocationProtocol.Blocks => blocks.DialAsync(channel, context, [Hash256.Zero]),
            _ => lightClient.DialAsync(channel, context, new(0)),
        };

        try
        {
            await foreach (ReadResult _ in channel.Reverse.ReadAllAsync(token)) { }
            Assert.That(dial.IsCompleted, Is.False);
            stopped.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => dial.WaitAsync(TimeSpan.FromSeconds(3), token));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dial.IsCanceled, Is.True);
                Assert.That(FailureCount(id, ReqRespFailureReason.Timeout), Is.EqualTo(beforeTimeouts));
            }
        }
        finally
        {
            await channel.CloseAsync();
        }
    }

    [Test]
    [CancelAfter(5_000)]
    public async Task Metadata_dial_sends_only_eof_before_reading_the_response(CancellationToken token)
    {
        LocalMetadataSource source = new();
        ISessionProtocol<Uint64Request, MetaDataV3> protocol = new MetaDataProtocolV3(source);
        RequestTiming timing = new();
        Channel channel = new();
        Task reply = ReplyAsync();
        try
        {
            MetaDataV3 response = await protocol.DialAsync(channel, NewPeerContext(), timing.Track(new Uint64Request(0))).WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(MetaDataV3.Encode(response), Is.EqualTo(MetaDataV3.Encode(source.Current)));
                Assert.That((timing.ChannelOpened, timing.Chunks, timing.Settled().IsCompletedSuccessfully), Is.EqualTo((true, 1, true)));
            }
            await reply;
        }
        finally
        {
            await channel.CloseAsync();
            await reply;
        }

        async Task ReplyAsync()
        {
            using ReadResult request = await channel.Reverse.ReadAsync(1, ReadBlockingMode.WaitAny, token);
            Assert.That(request.Result, Is.EqualTo(IOResult.Ended), "metadata carries no framing or request bytes");
            using ChannelStreamAdapter stream = new(channel.Reverse);
            await ReqRespFraming.WriteResponseChunkAsync(stream, ReqRespFraming.ResponseCode.Success, default, MetaDataV3.Encode(source.Current), token);
        }
    }

    [Test]
    [CancelAfter(5_000)]
    public async Task Goodbye_dial_returns_without_waiting_for_a_response([Values(1ul, ulong.MaxValue)] ulong reason, CancellationToken token)
    {
        ISessionProtocol<Uint64Request, ulong> protocol = new GoodbyeProtocol();
        Channel channel = new();
        Task<ulong> read = ReadAsync();
        try
        {
            ulong response = await protocol.DialAsync(channel, NewPeerContext(), new(reason)).WaitAsync(token);
            ulong request = await read;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.EqualTo(reason));
                Assert.That(request, Is.EqualTo(reason));
            }
        }
        finally
        {
            await channel.CloseAsync();
            await read;
        }

        async Task<ulong> ReadAsync()
        {
            using ChannelStreamAdapter stream = new(channel.Reverse);
            ulong request = Eth2PingProtocol.DecodeUint64(await ReqRespFraming.ReadRequestAsync(stream, sizeof(ulong), token));
            using ReadResult eof = await channel.Reverse.ReadAsync(1, ReadBlockingMode.WaitAny, token);
            Assert.That(eof.Result, Is.EqualTo(IOResult.Ended), "the request is half-closed before disconnecting");
            return request;
        }
    }

    public enum ResponseKind { Blocks, FuluColumns, GloasColumns, Envelopes }

    [Test]
    public async Task A_block_response_counts_each_read_chunk()
    {
        (_, _, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_000, 2_001);
        using MemoryStream response = new();
        await WriteBlockChunkAsync(response, chain[0]);
        response.Position = 0;
        RequestTiming timing = new();

        IReadOnlyList<ForkedSignedBeaconBlock> blocks = await new TestBlocksProtocol(Spec).ReadBlocksAsync(response, 1, timing: timing);

        Assert.That((blocks.Count, timing.Chunks), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task Every_response_reader_names_its_overall_bound([Values] ResponseKind kind)
    {
        using DrippingStream response = new([[]], Timeout.InfiniteTimeSpan);
        ReqRespTimeoutException? cut = await Assert.ThrowsAsync<ReqRespTimeoutException>(() =>
            ReadStreamedResponseAsync(kind, response, TimeSpan.FromMilliseconds(80)));

        Assert.That(cut!.Message, Is.EqualTo("timed out after 0.1 s, the bound for the whole response, with 0 chunks read"));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Streamed_response_classifies_an_aborted_read_as_a_timeout_only_at_its_deadline(
        [Values] ResponseKind kind, [Values] bool deadlineExpired, CancellationToken token)
    {
        using ChannelStreamAdapter response = new(AbortingChannel(deadlineExpired));
        TimeSpan bound = deadlineExpired ? ShortRespTimeout : Timeout.InfiniteTimeSpan;
        Assert.That(async () => await ReadStreamedResponseAsync(kind, response, bound).WaitAsync(token), deadlineExpired
            ? Throws.TypeOf<ReqRespTimeoutException>().With.InnerException.TypeOf<IOException>()
            : Throws.TypeOf<IOException>());
    }

    private static Task ReadStreamedResponseAsync(ResponseKind kind, Stream response, TimeSpan bound) =>
        kind switch
        {
            ResponseKind.Blocks => new TestBlocksProtocol(Spec).ReadBlocksAsync(response, 1, bound),
            ResponseKind.FuluColumns => new TestColumnsProtocol(Spec).ReadAsync(response, bound, gloas: false),
            ResponseKind.GloasColumns => new TestColumnsProtocol(Spec).ReadAsync(response, bound, gloas: true),
            _ => new TestEnvelopesProtocol(Spec).ReadAsync(response, bound),
        };

    private sealed class TestColumnsProtocol(BeaconChainSpec spec) : DataColumnSidecarsProtocolBase(spec)
    {
        public Task ReadAsync(Stream response, TimeSpan bound, bool gloas) => gloas
            ? ReadGloasSidecarChunksAsync(response, 1, "/test/columns/1", bound)
            : ReadSidecarChunksAsync(response, 1, "/test/columns/1", bound);
    }

    private sealed class TestEnvelopesProtocol(BeaconChainSpec spec) : ExecutionPayloadEnvelopesProtocolBase(spec)
    {
        public Task ReadAsync(Stream response, TimeSpan bound) => ReadEnvelopeChunksAsync(response, 1, "/test/envelopes/1", bound);
    }

    private static long FailureCount(string protocolId, ReqRespFailureReason reason) =>
        Metrics.BeaconChainReqRespFailures.TryGetValue(new ReqRespFailureKey(protocolId, reason), out long count) ? count : 0;

    private static Task WriteBlockChunkAsync(Stream stream, SignedBeaconBlock block)
    {
        byte[] contextBytes = ForkDigest.Compute(Spec, Spec.GetEpoch(block.Message!.Slot)).ToArray();
        return ReqRespFraming.WriteResponseChunkAsync(stream, ReqRespFraming.ResponseCode.Success, contextBytes, SignedBeaconBlock.Encode(block), default);
    }

    private static async Task<byte[]> EncodeRangeResponseAsync(int count)
    {
        (_, _, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_999, 3_000, 3_001);
        using MemoryStream encoded = new();
        for (int i = 0; i < count; i++)
        {
            await WriteBlockChunkAsync(encoded, chain[i % chain.Length]);
        }

        return encoded.ToArray();
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Range_order_and_root_uniqueness_are_checked_below_the_chunk_limit([Values] bool byRoot, [Values] bool duplicate, CancellationToken token)
    {
        (_, _, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_999, 3_000, 3_001);
        using MemoryStream response = new();
        await WriteBlockChunkAsync(response, chain[1]);
        await WriteBlockChunkAsync(response, duplicate || byRoot ? chain[1] : chain[0]);
        Channel channel = new();
        Task reply = Task.Run(async () =>
        {
            using ChannelStreamAdapter wire = new(channel.Reverse);
            await ReqRespFraming.ReadRequestAsync(wire, byRoot ? 64 : 24, token);
            await wire.WriteAsync(response.ToArray(), token);
            await channel.Reverse.WriteEofAsync(token);
        }, token);
        try
        {
            if (byRoot)
            {
                BeaconBlocksByRootProtocolV2 protocol = new(Spec, null!);
                await Assert.ThrowsAsync<Eth2ReqRespException>(() => protocol.DialAsync(channel, ReqRespTestChannel.Context(),
                    [SszRoots.HashTreeRoot(chain[0].Message!), SszRoots.HashTreeRoot(chain[1].Message!)]).WaitAsync(token));
            }
            else
            {
                BeaconBlocksByRangeProtocolV2 protocol = new(Spec, null!);
                await Assert.ThrowsAsync<Eth2ReqRespException>(() => protocol.DialAsync(channel, ReqRespTestChannel.Context(),
                    new BeaconBlocksByRangeDial(new() { StartSlot = 3_000, Count = 2, Step = 1 })).WaitAsync(token));
            }
            await reply.WaitAsync(token);
        }
        finally
        {
            await channel.CloseAsync();
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Block_listeners_apply_their_count_boundaries([Values] bool byHead, [Values(0UL, 129UL)] ulong count, CancellationToken token)
    {
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        byte[] request;
        Func<IChannel, ISessionContext, Task> listen;
        if (byHead)
        {
            request = new byte[40];
            BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(32), count);
            listen = new BeaconBlocksByHeadProtocolV1(Spec, store).ListenAsync;
        }
        else
        {
            if (count > 0)
            {
                (SignedBeaconBlock anchor, Hash256 anchorRoot, SignedBeaconBlock[] chain) =
                    TestChain.BuildLinkedChain(2_999, [.. Enumerable.Range(3_000, 129).Select(static slot => (ulong)slot)]);
                TestChain.Persist(store, anchor, anchorRoot, chain);
            }
            request = BeaconBlocksByRangeRequest.Encode(new BeaconBlocksByRangeRequest { StartSlot = 3_000, Count = count, Step = 1 });
            listen = new BeaconBlocksByRangeProtocolV2(Spec, store).ListenAsync;
        }
        List<ResponseChunk> chunks = await ReqRespTestChannel.ReadResponseAsync(listen, request, token);
        if (!byHead && count > 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chunks.Select(static c => c.Result), Is.All.EqualTo(ReqRespFraming.ResponseCode.Success));
                Assert.That(chunks.Select(chunk => SignedBeaconBlockCodec.Decode(chunk.Payload, Spec).Slot),
                    Is.EqualTo(Enumerable.Range(3_000, 128).Select(static slot => (ulong)slot)), "by-range clamps oversized requests to 128 slots");
            }
        }
        else
        {
            Assert.That(chunks.Select(static c => c.Result), Is.EqualTo(new[] { ReqRespFraming.ResponseCode.InvalidRequest }));
        }
    }

    private static async Task ReplyRangeAsync(IChannel channel, byte[] response, CancellationToken token)
    {
        using ChannelStreamAdapter wire = new(channel);
        await ReqRespFraming.ReadRequestAsync(wire, 3 * sizeof(ulong), token);
        await wire.WriteAsync(response, token);
        await channel.WriteEofAsync(token);
    }

    private static async Task WaitForClosureAsync(IChannel channel) => await channel;

    private sealed class RangeRequester : ISessionProtocol<BeaconBlocksByRangeRequest, IReadOnlyList<ForkedSignedBeaconBlock>>
    {
        private readonly BeaconBlocksByRangeProtocolV2 _protocol = new(Spec, null!);

        public string Id => _protocol.Id;
        public IChannel? Channel { get; private set; }

        public Task<IReadOnlyList<ForkedSignedBeaconBlock>> DialAsync(IChannel downChannel, ISessionContext context, BeaconBlocksByRangeRequest request)
        {
            Channel = downChannel;
            return _protocol.DialAsync(downChannel, context, new BeaconBlocksByRangeDial(request));
        }

        public Task ListenAsync(IChannel downChannel, ISessionContext context) => throw new NotSupportedException();
    }

    private sealed class RangeResponder(byte[] response, CancellationToken token) : ISessionListenerProtocol
    {
        public string Id => "/eth2/beacon_chain/req/beacon_blocks_by_range/2/ssz_snappy";
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ListenAsync(IChannel downChannel, ISessionContext context)
        {
            using ChannelStreamAdapter wire = new(downChannel);
            await ReqRespFraming.ReadRequestAsync(wire, 3 * sizeof(ulong), token);
            await wire.WriteAsync(response, token);
            await Release.Task.WaitAsync(token);
        }
    }

    private sealed class TestReqRespProtocol : ReqRespProtocolBase
    {
        public const string ProtocolId = "/test/reqresp-limits/1";

        public IAsyncDisposable? TryEnter(ISessionContext context, string protocolId) => TryEnterInbound(context, protocolId);

        public void Charge(ISessionContext context, ulong items)
        {
            if (TryChargeRequest(context, items, 128) > TimeSpan.Zero)
                throw new Eth2ReqRespException("budget unavailable", ReqRespFraming.ResponseCode.RateLimited);
        }

        public async Task ServeRejectedAsync(Stream stream, ISessionContext context, bool emptyRequest, CancellationToken token)
        {
            InboundRequest? request;
            while ((request = TryEnterInbound(context, ProtocolId)) is null)
                await Task.Delay(1, token);
            try
            {
                if (emptyRequest)
                {
                    await request!.AcceptRequestWithoutPayloadAsync(stream, token);
                }
                else
                {
                    await request!.ReadRequestAsync(stream, 1, token);
                }
                Assert.Fail("malformed request accepted");
            }
            catch (Eth2ReqRespException)
            {
                await stream.WriteAsync(new byte[] { 42 }, token);
            }
            finally
            {
                await request.DisposeAsync();
            }
        }
    }

    private sealed class TestBlocksProtocol(BeaconChainSpec spec) : BlocksProtocolBase(spec)
    {
        public const string ProtocolId = "/test/blocks-limits/1";

        public Task<IReadOnlyList<ForkedSignedBeaconBlock>> ReadBlocksAsync(Stream response, int maxBlocks, TimeSpan? overallTimeout = null, RequestTiming? timing = null) =>
            ReadBlockChunksAsync(response, maxBlocks, ProtocolId, overallTimeout, timing);
    }

    private sealed class RefillTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public TaskCompletionSource<Action> Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Task.Delay rounds fractional milliseconds down; run just after the timer's due time.
            Waiting.TrySetResult(() => { _now += dueTime + TimeSpan.FromMilliseconds(1); callback(state); });
            return new NoopTimer();
        }
        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static ISessionContext NewPeerContext(string host = "")
    {
        PeerId peerId = new Identity(privateKey: null, KeyType.Secp256K1).PeerId;
        ISessionContext context = ReqRespTestChannel.Context();
        context.State.RemoteAddress = Multiaddress.Decode($"{host}/p2p/{peerId}");
        return context;
    }

    private static async Task<List<byte[]>> EncodeBlockChunksAsync(int count)
    {
        (_, _, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(2_000, [.. Enumerable.Range(2_001, count).Select(static slot => (ulong)slot)]);
        List<byte[]> chunks = [];
        foreach (SignedBeaconBlock block in chain)
        {
            using MemoryStream buffer = new();
            await WriteBlockChunkAsync(buffer, block);
            chunks.Add(buffer.ToArray());
        }
        return chunks;
    }

    private sealed class DrippingStream(IReadOnlyList<byte[]> chunks, TimeSpan delayBeforeEachChunk) : Stream
    {
        private int _chunkIndex = -1;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_chunkIndex == -1 || _offset >= chunks[_chunkIndex].Length)
            {
                _chunkIndex++;
                _offset = 0;
                if (_chunkIndex >= chunks.Count)
                {
                    return 0;
                }

                await Task.Delay(delayBeforeEachChunk, cancellationToken);
            }

            byte[] chunk = chunks[_chunkIndex];
            int n = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsSpan(_offset, n).CopyTo(buffer.Span);
            _offset += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
