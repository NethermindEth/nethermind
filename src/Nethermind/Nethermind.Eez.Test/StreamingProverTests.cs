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
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using NUnit.Framework;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;
using OutboundFailure = Nethermind.Eez.Prove.OutboundFailure;
using ProveFailure = Nethermind.Eez.Prove.ProveFailure;

namespace Nethermind.Eez.Test;

public class StreamingProverTests
{
    [Test]
    public async Task Prove_ProverAnswersOnlyAFullWindow_KeepsTheWindowInFlight()
    {
        Server server = new(answerAfter: StreamingProver.MaxInFlight, static frame => Validated(frame.Block.Data));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

        Proof proof = await new StreamingProver(server, ProveService.V2).Prove(Request(40), ByteString.Empty, timeout.Token);

        Assert.That((proof.Proof_.ToStringUtf8(), server.MostUnanswered), Is.EqualTo(("proof", StreamingProver.MaxInFlight)),
            "the blocks go out without waiting for each answer, and never more than the window ahead");
    }

    [Test]
    public void Prove_ProverValidatesAnotherBlock_Throws()
    {
        Server server = new(answerAfter: 1, static frame => Validated(new BlockWitness { Number = frame.Block.Data.Number + 1, Hash = frame.Block.Data.Hash }));

        Assert.That(() => new StreamingProver(server, ProveService.V2).Prove(Request(3), ByteString.Empty, CancellationToken.None),
            Throws.TypeOf<ProveException>());
    }

    [TestCase(StatusCode.FailedPrecondition, true, ProveFailureKind.Actionable, TestName = "Prove_RefusalNamingAnEffect_IsActionable")]
    [TestCase(StatusCode.FailedPrecondition, false, ProveFailureKind.Backend, TestName = "Prove_RefusalWithoutDetails_RefusesTheBatch")]
    [TestCase(StatusCode.Unavailable, true, ProveFailureKind.Retryable, TestName = "Prove_UnavailableWithDetails_IsRetryable")]
    public async Task Prove_ProverRejectsABlock_ClassifiesTheRejection(StatusCode code, bool details, ProveFailureKind expected)
    {
        ValueHash256 hash = Keccak.Compute("outbound").ValueHash256;
        ProveFailure failure = new() { Outbound = new OutboundFailure { TransactionIndex = 3, TransactionHash = ByteString.CopyFrom(hash.Bytes) } };
        Server server = new(answerAfter: 1, frame => new ServerFrame
        {
            Rejected = new Rejected { Code = (int)code, Message = "refused", Details = details ? failure.ToByteString() : ByteString.Empty },
        });

        ProveException e = (await Assert.ThrowsAsync<ProveException>(() => new StreamingProver(server, ProveService.V1).Prove(Request(1), null, CancellationToken.None)))!;

        Assert.That((e.Kind, e.Refused), Is.EqualTo((expected, expected == ProveFailureKind.Actionable ? new RefusedEffect(true, 3, hash) : (RefusedEffect?)null)),
            "the effect a prover names in the Rejected details lets the composer drop it");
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
        ProveRequest request = new(1, 1, 1, RollupXAnchorBatch.Build(1, Keccak.Zero, Keccak.Zero, 1, [TestItem.AddressA]), [],
            new RollupXEvidence(new Begin(), [new BlockWitness { Number = 1, Hash = ByteString.CopyFrom(new byte[32]) }],
                new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], new L1PostingContext()));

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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(quorum.CanProve(required), Is.True);
            Assert.That(quorum.For(required).VerificationKeys, Is.EqualTo(new[] { default, keys[1], keys[2], default }));
            Assert.That(quorum.CanProve(required with { Blocks = 18 }), Is.False);
        }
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

        public Server(int answerAfter, Func<ClientFrame, ServerFrame> answer) => _ = Run(answerAfter, answer);

        public int MostUnanswered { get; private set; }

        private async Task Run(int answerAfter, Func<ClientFrame, ServerFrame> answer)
        {
            ClientFrame begin = await _requests.Reader.ReadAsync();
            await _responses.Writer.WriteAsync(new ServerFrame { RequestId = begin.RequestId, SessionId = ByteString.CopyFromUtf8("session"), Ready = new Ready() });
            List<ClientFrame> waiting = [];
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
