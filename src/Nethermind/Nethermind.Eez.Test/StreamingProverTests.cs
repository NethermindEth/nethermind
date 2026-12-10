// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using NSubstitute;
using NUnit.Framework;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using InboundFailure = Nethermind.Eez.Prove.InboundFailure;
using OutboundFailure = Nethermind.Eez.Prove.OutboundFailure;
using ProveFailure = Nethermind.Eez.Prove.ProveFailure;

namespace Nethermind.Eez.Test;

public class StreamingProverTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task Prove_ProverAnswersOnlyAFullWindow_KeepsTheWindowInFlight(bool earlyWindow)
    {
        Server server = new(answerAfter: StreamingProver.MaxInFlight, static frame => Validated(frame.Block.Data), earlyWindow);
        ProveService service = earlyWindow ? ProveService.V1 with { EarlyWindow = true } : ProveService.V2;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        Proof proof = await new StreamingProver(server, service).Prove(Request(40), earlyWindow ? null : ByteString.Empty, timeout.Token);
        Assert.That((proof.Proof_.ToStringUtf8(), server.MostUnanswered, server.ReceivedEarly),
            Is.EqualTo(("proof", StreamingProver.MaxInFlight, earlyWindow)),
            "the blocks go out without waiting for each answer, and never more than the window ahead");
    }

    [Test]
    public void Prove_ProverValidatesAnotherBlock_Throws()
    {
        Server server = new(answerAfter: 1, static frame => Validated(new BlockWitness { Number = frame.Block.Data.Number + 1, Hash = frame.Block.Data.Hash }));
        Assert.That(() => new StreamingProver(server, ProveService.V2).Prove(Request(3), ByteString.Empty, CancellationToken.None),
            Throws.TypeOf<ProveException>());
    }

    private static readonly ValueHash256 RefusedHash = Keccak.Compute("refused").ValueHash256;

    private static IEnumerable<TestCaseData> Rejections()
    {
        ByteString outbound = new ProveFailure { Outbound = new OutboundFailure { TransactionIndex = 3, TransactionHash = ByteString.CopyFrom(RefusedHash.Bytes) } }.ToByteString();
        ByteString inbound = new ProveFailure { Inbound = new InboundFailure { EntryIndex = 5, EntryHash = ByteString.CopyFrom(RefusedHash.Bytes) } }.ToByteString();
        ByteString shortHash = new ProveFailure { Inbound = new InboundFailure { EntryIndex = 5, EntryHash = ByteString.CopyFrom(new byte[31]) } }.ToByteString();
        ByteString garbage = ByteString.CopyFrom(0xff, 0xff, 0xff);
        yield return Rejection(false, StatusCode.FailedPrecondition, outbound, ProveFailureKind.Actionable, new RefusedEffect(true, 3, RefusedHash), "RefusalNamingAnOutboundEffect_IsActionable");
        yield return Rejection(false, StatusCode.FailedPrecondition, inbound, ProveFailureKind.Actionable, new RefusedEffect(false, 5, RefusedHash), "RefusalNamingAnInboundEntry_IsActionable");
        yield return Rejection(false, StatusCode.FailedPrecondition, shortHash, ProveFailureKind.Backend, null, "RefusalWithA31ByteHash_RefusesTheBatch");
        yield return Rejection(false, StatusCode.FailedPrecondition, garbage, ProveFailureKind.Backend, null, "RefusalWithGarbageDetails_RefusesTheBatch");
        yield return Rejection(false, StatusCode.FailedPrecondition, ByteString.Empty, ProveFailureKind.Backend, null, "RefusalWithoutDetails_RefusesTheBatch");
        yield return Rejection(false, StatusCode.Unavailable, outbound, ProveFailureKind.Retryable, null, "UnavailableWithDetails_IsRetryable");
        yield return Rejection(false, StatusCode.ResourceExhausted, ByteString.Empty, ProveFailureKind.Backend, null, "V1ResourceExhausted_RefusesTheBatch");
        yield return Rejection(true, StatusCode.ResourceExhausted, ByteString.Empty, ProveFailureKind.Retryable, null, "V2ResourceExhausted_IsRetryable");
        yield return Rejection(false, StatusCode.NotFound, ByteString.Empty, ProveFailureKind.Retryable, null, "V1SessionNotFound_IsRetryable");
        yield return Rejection(true, StatusCode.NotFound, ByteString.Empty, ProveFailureKind.Backend, null, "V2SessionNotFound_RefusesTheBatch");
    }

    private static TestCaseData Rejection(bool v2, StatusCode code, ByteString details, ProveFailureKind expected, RefusedEffect? refused, string name) =>
        new TestCaseData(v2, code, details, expected, refused).SetName("Prove_" + name);

    [TestCaseSource(nameof(Rejections))]
    [CancelAfter(10_000)]
    public async Task Prove_ProverRejectsABlock_ClassifiesTheRejection(bool v2, StatusCode code, ByteString details, ProveFailureKind expected,
        RefusedEffect? refused, CancellationToken token)
    {
        Server server = new(answerAfter: 1, frame => new ServerFrame { Rejected = new Rejected { Code = (int)code, Message = "refused", Details = details } });
        ProveException e = (await Assert.ThrowsAsync<ProveException>(() =>
            new StreamingProver(server, v2 ? ProveService.V2 : ProveService.V1).Prove(Request(1), v2 ? ByteString.Empty : null, token)))!;
        Assert.That((e.Kind, e.Refused), Is.EqualTo((expected, refused)), "the effect a prover names in the Rejected details lets the composer drop it");
    }

    [TestCase(false, StatusCode.FailedPrecondition, true, ProveFailureKind.Actionable, TestName = "Failure_V1RefusalWithStatusDetails_IsActionable")]
    [TestCase(false, StatusCode.FailedPrecondition, false, ProveFailureKind.Backend, TestName = "Failure_V1RefusalWithoutStatusDetails_RefusesTheBatch")]
    [TestCase(false, StatusCode.ResourceExhausted, false, ProveFailureKind.Backend, TestName = "Failure_V1ResourceExhausted_RefusesTheBatch")]
    [TestCase(true, StatusCode.ResourceExhausted, false, ProveFailureKind.Retryable, TestName = "Failure_V2ResourceExhausted_IsRetryable")]
    [TestCase(false, StatusCode.Aborted, false, ProveFailureKind.Retryable, TestName = "Failure_V1Aborted_IsRetryable")]
    [TestCase(false, StatusCode.DeadlineExceeded, false, ProveFailureKind.Retryable, TestName = "Failure_V1DeadlineExceeded_IsRetryable")]
    public void Failure_CallFails_ClassifiesTheStatus(bool v2, StatusCode code, bool details, ProveFailureKind expected)
    {
        ProveFailure failure = new() { Outbound = new OutboundFailure { TransactionIndex = 3, TransactionHash = ByteString.CopyFrom(RefusedHash.Bytes) } };
        Metadata trailers = details ? new Metadata { { StreamingProver.StatusDetailsTrailer, failure.ToByteArray() } } : [];
        StreamingProver prover = new(Substitute.For<CallInvoker>(), v2 ? ProveService.V2 : ProveService.V1);
        ProveException e = (ProveException)prover.Failure(new RpcException(new Status(code, "refused"), trailers), "Prove 1-1", CancellationToken.None);
        Assert.That((e.Kind, e.Refused), Is.EqualTo((expected, expected == ProveFailureKind.Actionable ? new RefusedEffect(true, 3, RefusedHash) : (RefusedEffect?)null)),
            "a prove.v1 refusal carries its ProveFailure in the grpc-status-details-bin trailer");
    }

    [Test]
    public void Printable_ProverMessage_IsCutAndEscaped()
    {
        string printable = StreamingProver.Printable("line\nforged\u001b[31m" + new string('a', 1_000));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(printable, Does.StartWith("line\\u000aforged\\u001b[31m"));
        Assert.That(printable, Has.Length.EqualTo(StreamingProver.MaxMessageLength + 2 * 5 + 3));
        Assert.That(printable, Does.EndWith("..."));
        Assert.That(printable.Any(char.IsControl), Is.False);
    }

    [Test]
    public async Task Prove_AfterTheCapabilitiesAreReadAgain_CarriesTheNewIdentity()
    {
        IdentityProver prover = new();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(prover);
        await using WebApplication app = builder.Build();
        app.MapGrpcService<IdentityProver>();
        await app.StartAsync();
        using StreamingAttester attester = new(GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = app.GetTestServer().CreateHandler() }),
            ProveService.V2, TestItem.AddressA, TestItem.AddressB);
        ProveRequest request = new(1, 1, 1, RollupXAnchorBatch.Build(1, Keccak.Zero, Keccak.Zero, 1, [TestItem.AddressA]), new Begin(),
            [new BlockWitness { Number = 1, Hash = ByteString.CopyFrom(new byte[32]) }], RollupXPublicInputs.Instance,
            new BlobSettlement(new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], new L1PostingContext()));
        Assert.That(() => attester.Prove(request, CancellationToken.None), Throws.TypeOf<ProveException>());
        await attester.Capabilities(CancellationToken.None);
        Assert.That(() => attester.Prove(request, CancellationToken.None), Throws.TypeOf<ProveException>());
        Assert.That(prover.Sent, Is.EqualTo(new[] { "v1", "v2" }), "an upgraded prover's identity reaches the sessions after its capabilities are read again");
    }

    [Test]
    public void For_KnownQuorum_FiltersAllLimitsForTheActualBatch()
    {
        ValueHash256[] keys = [Keccak.Compute("a"), Keccak.Compute("b"), Keccak.Compute("c"), default];
        SessionLimits required = new(12, 800, 200, 300);
        SessionQuorum quorum = new(new QuorumRegistration(2, keys),
            [new(30, 2_000, 199, 100), new(12, 1_000, 200, 400), new(18, 900, 400, 300), SessionLimits.None]);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(quorum.CanProve(required), Is.True);
        Assert.That(quorum.For(required).VerificationKeys, Is.EqualTo(new[] { default, keys[1], keys[2], default }));
        Assert.That(quorum.CanProve(required with { Blocks = 18 }), Is.False);
    }

    [Test]
    public void UpperBound_UsesTheThresholdRankForEveryLimit()
    {
        ValueHash256[] keys = [Keccak.Compute("a"), Keccak.Compute("b"), Keccak.Compute("c")];
        SessionQuorum quorum = new(new QuorumRegistration(2, keys),
            [new(300, 900, 200, 400), new(60, 800, 300, 500), new(60, 700, 400, 300)]);

        Assert.That(quorum.UpperBound, Is.EqualTo(new SessionLimits(60, 800, 300, 400)));
    }

    [Test]
    public void For_TooFewCapabilities_UsesAnUnknownRegisteredProver()
    {
        ValueHash256[] keys = [Keccak.Compute("a"), Keccak.Compute("b")];
        SessionLimits required = new(12, 800, 200, 300);
        SessionQuorum quorum = new(new QuorumRegistration(2, keys), [required, null]);
        Assert.That(quorum.For(required).VerificationKeys, Is.EqualTo(keys));
    }

    private static StreamingProveRequest Request(int blocks) =>
        new(new Begin(), [.. Enumerable.Range(1, blocks).Select(static n => new BlockWitness { Number = (ulong)n, Hash = ByteString.CopyFrom([(byte)n]) })],
            new Finalize());

    private static ServerFrame Validated(BlockWitness block) => new() { Validated = new Validated { Number = block.Number, Hash = block.Hash } };

    /// <summary>A prover whose validation identity changes on every capabilities read, and that refuses every session.</summary>
    private sealed class IdentityProver : Prover.ProverBase
    {
        private int _reads;

        public List<string> Sent { get; } = [];

        public override Task<CapabilitiesResponse> Capabilities(CapabilitiesRequest request, ServerCallContext context) =>
            Task.FromResult(new CapabilitiesResponse { ValidationIdentity = ByteString.CopyFromUtf8($"v{++_reads}") });

        public override Task ProveStream(IAsyncStreamReader<ClientFrame> requestStream, IServerStreamWriter<ServerFrame> responseStream, ServerCallContext context)
        {
            Sent.Add(Encoding.UTF8.GetString(context.RequestHeaders.GetValueBytes(StreamingProver.ValidationIdentityHeader)!));
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "stale identity"));
        }
    }

    /// <summary>A prover that answers the frames after Begin only once <paramref name="answerAfter"/> of them wait, or Finalize arrives.</summary>
    private sealed class Server : CallInvoker
    {
        private readonly Channel<ClientFrame> _requests = Channel.CreateUnbounded<ClientFrame>();
        private readonly Channel<ServerFrame> _responses = Channel.CreateUnbounded<ServerFrame>();

        public Server(int answerAfter, Func<ClientFrame, ServerFrame> answer, bool waitForEarly = false) => _ = Run(answerAfter, answer, waitForEarly);

        public int MostUnanswered { get; private set; }
        public bool ReceivedEarly { get; private set; }

        private async Task Run(int answerAfter, Func<ClientFrame, ServerFrame> answer, bool waitForEarly)
        {
            ClientFrame begin = await _requests.Reader.ReadAsync();
            ByteString sessionId = ByteString.CopyFrom(new byte[32]);
            List<ClientFrame> waiting = [];
            if (waitForEarly)
            {
                ClientFrame early = await _requests.Reader.ReadAsync();
                ReceivedEarly = early.Block is not null && early.SessionId.IsEmpty && early.Epoch == 0;
                waiting.Add(early);
            }
            await _responses.Writer.WriteAsync(new ServerFrame
            {
                RequestId = begin.RequestId,
                SessionId = sessionId,
                Epoch = 1,
                Ready = new Ready { ValidatedThrough = begin.Begin.AnchorNumber, ValidatedHash = begin.Begin.AnchorHash },
            });
            while (await _requests.Reader.WaitToReadAsync())
            {
                ClientFrame frame = await _requests.Reader.ReadAsync();
                waiting.Add(frame);
                MostUnanswered = Math.Max(MostUnanswered, waiting.Count + _requests.Reader.Count);
                bool final = frame.KindCase == ClientFrame.KindOneofCase.Finalize;
                if (waiting.Count < answerAfter && !final) continue;
                foreach (ClientFrame answered in waiting)
                {
                    ServerFrame response = answered.KindCase == ClientFrame.KindOneofCase.Finalize
                        ? new ServerFrame { Proof = new Proof { Proof_ = ByteString.CopyFromUtf8("proof") } }
                        : answer(answered);
                    response.RequestId = answered.RequestId;
                    response.SessionId = sessionId;
                    response.Epoch = 1;
                    await _responses.Writer.WriteAsync(response);
                }

                waiting.Clear();
            }
        }

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options) =>
            new((IClientStreamWriter<TRequest>)(object)new Writer(_requests.Writer), (IAsyncStreamReader<TResponse>)(object)new Reader(_responses.Reader),
                Task.FromResult(new Metadata()), static () => Status.DefaultSuccess, static () => [], static () => { });

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
            throw new NotSupportedException();

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options,
            TRequest request) => throw new NotSupportedException();

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host,
            CallOptions options, TRequest request) => throw new NotSupportedException();

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method,
            string? host, CallOptions options) => throw new NotSupportedException();
    }

    private sealed class Writer(ChannelWriter<ClientFrame> requests) : IClientStreamWriter<ClientFrame>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ClientFrame message) => requests.WriteAsync(message).AsTask();

        public Task WriteAsync(ClientFrame message, CancellationToken cancellationToken) => requests.WriteAsync(message, cancellationToken).AsTask();

        public Task CompleteAsync()
        {
            requests.Complete();
            return Task.CompletedTask;
        }
    }

    private sealed class Reader(ChannelReader<ServerFrame> responses) : IAsyncStreamReader<ServerFrame>
    {
        public ServerFrame Current { get; private set; } = null!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (!await responses.WaitToReadAsync(cancellationToken)) return false;
            Current = await responses.ReadAsync(cancellationToken);
            return true;
        }
    }
}
