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
using Nethermind.Logging;
using NUnit.Framework;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Test;

public class StreamingProverTests
{
    [Test]
    public async Task Prove_ProverAnswersOnlyAFullWindow_KeepsTheWindowInFlight()
    {
        Server server = new(answerAfter: StreamingProver.MaxInFlight, static frame => Validated(frame.Block.Data));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

        Proof proof = await new StreamingProver(new Prover.ProverClient(server)).Prove(Request(40), ByteString.Empty, timeout.Token);

        Assert.That((proof.Proof_.ToStringUtf8(), server.MostUnanswered), Is.EqualTo(("proof", StreamingProver.MaxInFlight)),
            "the blocks go out without waiting for each answer, and never more than the window ahead");
    }

    [Test]
    public void Prove_ProverValidatesAnotherBlock_Throws()
    {
        Server server = new(answerAfter: 1, static frame => Validated(new BlockWitness { Number = frame.Block.Data.Number + 1, Hash = frame.Block.Data.Hash }));

        Assert.That(() => new StreamingProver(new Prover.ProverClient(server)).Prove(Request(3), ByteString.Empty, CancellationToken.None),
            Throws.TypeOf<ProveException>());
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
            TestItem.AddressA, TestItem.AddressB);
        ProveRequest request = new(1, 1, 1, RollupXAnchorBatch.Build(1, Keccak.Zero, Keccak.Zero, 1, [TestItem.AddressA]), [],
            new RollupXEvidence(new Begin(), [new BlockWitness { Number = 1, Hash = ByteString.CopyFrom(new byte[32]) }],
                new ShardBlobNetworkWrapper([new byte[1]], [], [], ProofVersion.V1), [Keccak.Compute("blob")], new L1PostingContext()));

        Assert.That(() => attester.Prove(request, CancellationToken.None), Throws.TypeOf<ProveException>());
        await attester.Capabilities(CancellationToken.None);
        Assert.That(() => attester.Prove(request, CancellationToken.None), Throws.TypeOf<ProveException>());

        Assert.That(prover.Sent, Is.EqualTo(new[] { "v1", "v2" }), "an upgraded prover's identity reaches the sessions after its capabilities are read again");
    }

    [TestCase(3, 120UL, 500UL, TestName = "Tightest_AttesterTakingLessThanASyncInterval_IsLeftOut")]
    [TestCase(1, 120UL, 2_000UL, TestName = "Tightest_QuorumOfOne_TakesTheAttesterTakingTheMostBytes")]
    [TestCase(2, 120UL, 1_000UL, TestName = "Tightest_SmallerAttesterBeyondTheQuorum_DoesNotShrinkTheBatch")]
    public void Tightest_Answers_SizesTheBatchForAQuorum(int threshold, ulong blocks, ulong bytes)
    {
        (Address, CapabilitiesResponse?)[] answers =
        [
            (TestItem.AddressA, Capabilities(blocks: 300, bytes: 1_000)),
            (TestItem.AddressB, Capabilities(blocks: 5, bytes: 10)),
            (TestItem.AddressC, Capabilities(blocks: 120, bytes: 2_000)),
            (TestItem.AddressD, null),
            (TestItem.AddressE, Capabilities(blocks: 300, bytes: 500)),
        ];

        Assert.That(SessionLimits.Tightest(answers, threshold, syncInterval: 6, LimboLogs.Instance.GetClassLogger<StreamingProverTests>()),
            Is.EqualTo(new SessionLimits(blocks, bytes, bytes, bytes)));
    }

    [Test]
    public void Asked_AttesterTakingLessThanTheLimits_IsNotAsked()
    {
        ValueHash256[] keys = [Keccak.Compute("a"), Keccak.Compute("b"), Keccak.Compute("c"), default];
        (Address, CapabilitiesResponse?)[] answers =
        [
            (TestItem.AddressA, Capabilities(blocks: 300, bytes: 1_000)),
            (TestItem.AddressB, Capabilities(blocks: 300, bytes: 500)),
            (TestItem.AddressC, null),
            (TestItem.AddressD, Capabilities(blocks: 300, bytes: 1_000)),
        ];

        QuorumRegistration asked = SessionLimits.Asked(new QuorumRegistration(2, keys), answers, new SessionLimits(120, 1_000, 1_000, 1_000),
            LimboLogs.Instance.GetClassLogger<StreamingProverTests>());

        Assert.That(asked.VerificationKeys, Is.EqualTo(new[] { keys[0], default, keys[2], default }),
            "an attester that would refuse the batch is not asked; one whose limits are unknown still is");
    }

    private static CapabilitiesResponse Capabilities(ulong blocks, ulong bytes) =>
        new() { MaxWindowBlocks = blocks, MaxRequestBytes = bytes, MaxRequestWitnessItems = bytes, MaxMessageBytes = bytes };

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
