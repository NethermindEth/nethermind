// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using L1PostingContext = Nethermind.Eez.Prove.V2.L1PostingContext;
using StreamBlock = Nethermind.Eez.Prove.V2.Block;
using SettlementBatch = Nethermind.Eez.Execution.Settlement.PostBatch;

namespace Nethermind.Eez.Test;

[TestFixture(StatelessFixtures.Window84, 79, 84)]
public class StreamingEndpointTests(string fixture, int from, int to)
{
    private EndpointServer _server = null!;

    [SetUp]
    public async Task SetUp() => _server = await EndpointServer.Start(fixture);

    [TearDown]
    public async Task TearDown()
    {
        if (_server is not null) await _server.DisposeAsync();
    }

    [Test]
    public async Task ProveStream_GrantedComposer_ReturnsIndependentProofAndEof([Values] bool tls, [Values("prove.v1", "prove.v2")] string wire,
        [Values] bool live)
    {
        if (!tls)
        {
            await _server.DisposeAsync();
            _server = await EndpointServer.Start(fixture, tls: false);
        }
        using GrpcChannel channel = _server.Channel(_server.Tls.ClientA);
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = OpenStream(channel, wire, Options());
        ServerFrame current = await Begin(call);
        foreach (BlockWitness block in _server.Window.Blocks)
        {
            await call.RequestStream.WriteAsync(new ClientFrame { SessionId = current.SessionId, Epoch = current.Epoch, RequestId = block.Number, Block = new StreamBlock { Data = block } });
            Assert.That(await call.ResponseStream.MoveNext(), Is.True, "each accepted block has a correlated response");
            current = call.ResponseStream.Current;
            Assert.That(current.Validated?.Hash, Is.EqualTo(block.Hash), "production DI resolves the actual block executor");
        }
        JsonElement oracle = StatelessFixtures.ReadJson(fixture, "oracle.json");
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(_server.Window.Calldata.Span);
        ulong timestamp = Rlp.Decode<Nethermind.Core.Block>(_server.Window.Blocks[^1].Rlp.ToByteArray())!.Timestamp;
        L1PostingTarget target = new(timestamp, TestItem.KeccakA);
        if (live) batch = batch with { BlockNumber = ulong.MaxValue };
        EezSettlementContext context = new(1, 0, Address.Zero, new ValueHash256(oracle.GetProperty("proof_system_vkey").GetString()!), 0);
        string expectedHash = live
            ? Rollup0ConditionalFinalizerTests.LiveDigest(batch, context, target).Bytes.ToHexString(true)
            : oracle.GetProperty("public_inputs_hash").GetString()!;
        string expectedSignature = live
            ? new EezAttestationSigner(AttesterServer.AttesterKey).Sign(new ValueHash256(expectedHash)).ToHexString(true)
            : (oracle.TryGetProperty("mined_proof", out JsonElement mined) ? mined : oracle.GetProperty("expected_test_signature")).GetString()!;
        await call.RequestStream.WriteAsync(new ClientFrame
        {
            SessionId = current.SessionId,
            Epoch = current.Epoch,
            RequestId = 999,
            Finalize = new Finalize
            {
                FromBlock = (ulong)from,
                ToBlock = (ulong)to,
                TerminalHash = _server.Window.Blocks[^1].Hash,
                Settlement = new SettlementInput
                {
                    AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch)),
                    PostingContext = live ? new L1PostingContext { ParentHash = ByteString.CopyFrom(TestItem.KeccakA.Bytes), TargetTimestamp = timestamp } : null,
                },
            }
        });
        await call.RequestStream.CompleteAsync();
        Assert.That(await call.ResponseStream.MoveNext(), Is.True, "accepted Finalize drains through a client half-close");
        Proof proof = call.ResponseStream.Current.Proof;
        Assert.That(proof, Is.Not.Null, "production endpoint must execute and sign, not return a placeholder");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proof.PublicInputsHash.ToByteArray().ToHexString(true), Is.EqualTo(expectedHash), "independent public-input oracle, bound to the live target");
            Assert.That(proof.Proof_.ToByteArray().ToHexString(true), Is.EqualTo(expectedSignature), "independent signature");
            Assert.That(call.ResponseStream.Current.RequestId, Is.EqualTo(999), "Proof preserves Finalize correlation");
        }
        Assert.That(await call.ResponseStream.MoveNext(), Is.False, "Proof ends the server stream");
        await _server.Admission.WaitUntilIdle();
    }

    [TestCase("none", TestName = "ProveStream_WithoutClientCertificate_FailsTheHandshake")]
    [TestCase("self-signed", TestName = "ProveStream_CertificateOutsideTheCa_FailsTheHandshake")]
    [TestCase("plaintext", TestName = "ProveStream_PlaintextToTheTlsListener_FailsTheHandshake")]
    public async Task ProveStream_UnauthenticatedClient_DoesNotReachTheBackend(string client)
    {
        using X509Certificate2 selfSigned = TestTls.Create("composer-a", null);
        using GrpcChannel channel = client == "plaintext"
            ? GrpcChannel.ForAddress(new UriBuilder(_server.Address) { Scheme = "http" }.Uri)
            : _server.Channel(client == "self-signed" ? selfSigned : null);
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = OpenStream(channel, "prove.v2", Options());
        Task<bool> response = call.ResponseStream.MoveNext();
        try { await call.RequestStream.WriteAsync(new ClientFrame { Begin = _server.Anchor }); }
        catch (Exception exception) when (exception is IOException or RpcException) { }
        RpcException failure = (await Assert.ThrowsAsync<RpcException>(async () => await response))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.StatusCode, Is.AnyOf(StatusCode.Unavailable, StatusCode.Internal), $"the TLS handshake, not the gRPC handler, refuses the client: {failure}");
            Assert.That(failure.Status.Detail, Does.StartWith("Error starting gRPC call"), "the refusal happens before any gRPC status is produced by the server");
        }
        using BackendAdmission.BackendLease? lease = _server.Admission.TryAcquire();
        Assert.That(lease, Is.Not.Null, "a rejected connection never holds the backend");
    }

    [Test]
    public async Task UngrantedLeafOfTheCa_IsPermissionDeniedOnEveryMethod()
    {
        using X509Certificate2 ungranted = TestTls.Create("other", _server.Tls.Authority);
        using GrpcChannel channel = _server.Channel(ungranted);
        RpcException capabilities = (await Assert.ThrowsAsync<RpcException>(async () =>
            await new Nethermind.Eez.Prove.V2.Prover.ProverClient(channel).CapabilitiesAsync(new Nethermind.Eez.Prove.V2.CapabilitiesRequest(), Options())))!;
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = OpenStream(channel, "prove.v2", Options());
        RpcException stream = (await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseStream.MoveNext()))!;
        foreach (RpcException denied in new[] { capabilities, stream })
            Assert.That((denied.StatusCode, denied.Status.Detail), Is.EqualTo((StatusCode.PermissionDenied, "client certificate is not authorized")));
        using BackendAdmission.BackendLease? lease = _server.Admission.TryAcquire();
        Assert.That(lease, Is.Not.Null, "a denied caller never holds the backend");
    }

    [Test]
    public async Task Resume_RealTlsCertificateOwner_PreservesProgressAndRejectsAnotherGrantedOwner()
    {
        using GrpcChannel channelA = _server.Channel(_server.Tls.ClientA);
        ServerFrame ready;
        using (AsyncDuplexStreamingCall<ClientFrame, ServerFrame> first = OpenStream(channelA, "prove.v2", Options()))
        {
            ready = await Begin(first);
            BlockWitness block = _server.Window.Blocks[0];
            await first.RequestStream.WriteAsync(new ClientFrame { SessionId = ready.SessionId, Epoch = ready.Epoch, RequestId = 2, Block = new StreamBlock { Data = block } });
            Assert.That(await first.ResponseStream.MoveNext(), Is.True, "first owner validates a real block before detaching");
            ready = first.ResponseStream.Current;
            Assert.That(ready.Validated?.Hash, Is.EqualTo(block.Hash), "retained progress comes from execution");
            await first.RequestStream.CompleteAsync();
            Assert.That(await first.ResponseStream.MoveNext(), Is.False, "half-close detaches without canceling the retained session");
        }
        using GrpcChannel channelB = _server.Channel(_server.Tls.ClientB);
        using (AsyncDuplexStreamingCall<ClientFrame, ServerFrame> other = OpenStream(channelB, "prove.v2", Options(new Metadata
            { { "owner", TestTls.Fingerprint(_server.Tls.ClientA) } })))
        {
            await other.RequestStream.WriteAsync(new ClientFrame { SessionId = ready.SessionId, RequestId = 3, Resume = new Resume() });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await other.ResponseStream.MoveNext(), Is.True, "another owner receives a correlated refusal");
                Assert.That(other.ResponseStream.Current.Rejected?.Code, Is.EqualTo((int)StatusCode.NotFound), "another granted certificate cannot take the first owner's session");
            }
            await other.RequestStream.CompleteAsync();
            Assert.That(await other.ResponseStream.MoveNext(), Is.False, "a foreign resume does not attach");
        }
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> resumed = OpenStream(channelA, "prove.v2", Options());
        await resumed.RequestStream.WriteAsync(new ClientFrame { SessionId = ready.SessionId, RequestId = 4, Resume = new Resume() });
        Assert.That(await resumed.ResponseStream.MoveNext(), Is.True, "the original authenticated owner can resume");
        ServerFrame attachment = resumed.ResponseStream.Current;
        Assert.That((attachment.Ready?.ValidatedThrough, attachment.Epoch), Is.EqualTo(((ulong?)from, ready.Epoch + 1)), "resume keeps progress and fences the old epoch");
        await resumed.RequestStream.CompleteAsync();
        Assert.That(await resumed.ResponseStream.MoveNext(), Is.False, "the resumed attachment detaches cleanly");
    }

    [Test]
    public async Task Prove_UnaryV1_IsUnimplemented()
    {
        using GrpcChannel channel = _server.Channel(_server.Tls.ClientA);
        Marshaller<byte[]> raw = Marshallers.Create(static (byte[] bytes) => bytes, static bytes => bytes);
        Method<byte[], byte[]> prove = new(MethodType.ClientStreaming, "prove.v1.Prover", "Prove", raw, raw);
        using AsyncClientStreamingCall<byte[], byte[]> call = channel.CreateCallInvoker().AsyncClientStreamingCall(prove, null, Options());
        try
        {
            await call.RequestStream.WriteAsync([1]);
            await call.RequestStream.CompleteAsync();
        }
        catch (RpcException) { }
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync))!;
        Assert.That(exception.StatusCode, Is.EqualTo(StatusCode.Unimplemented), "the attester serves only ProveStream, as upstream does");
    }

    private async Task<ServerFrame> Begin(AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call)
    {
        await call.RequestStream.WriteAsync(new ClientFrame { RequestId = 1, Begin = _server.Anchor });
        Assert.That(await call.ResponseStream.MoveNext(), Is.True, "authenticated Begin returns Ready");
        ServerFrame ready = call.ResponseStream.Current;
        Assert.That(ready.Ready?.ValidatedThrough, Is.EqualTo((ulong)from - 1), "Ready binds the configured rollup anchor");
        return ready;
    }

    internal static AsyncDuplexStreamingCall<ClientFrame, ServerFrame> OpenStream(GrpcChannel channel, string wire, CallOptions options)
    {
        if (wire is not ("prove.v1" or "prove.v2")) throw new ArgumentOutOfRangeException(nameof(wire));
        Method<ClientFrame, ServerFrame> method = new(MethodType.DuplexStreaming, wire + ".Prover", "ProveStream",
            Marshallers.Create<ClientFrame>(static frame => frame.ToByteArray(), ClientFrame.Parser.ParseFrom),
            Marshallers.Create<ServerFrame>(static frame => frame.ToByteArray(), ServerFrame.Parser.ParseFrom));
        return channel.CreateCallInvoker().AsyncDuplexStreamingCall(method, null, options);
    }

    private static CallOptions Options(Metadata? headers = null) => new(headers, DateTime.UtcNow.AddSeconds(30));

    internal sealed class EndpointServer : IAsyncDisposable
    {
        private readonly WindowLimits _limits;
        private readonly bool _tls;
        private WebApplication _app = null!;
        private StreamingRuntime? _runtime;
        internal TestTls Tls { get; } = new();
        internal RecordedWindow Window { get; }
        internal Begin Anchor { get; }
        internal BackendAdmission Admission { get; private set; } = null!;
        internal Uri Address { get; private set; } = null!;

        private EndpointServer(string fixture, WindowLimits? limits, bool tls)
        {
            _limits = limits ?? new WindowLimits(8, 16 * 1024 * 1024, 100_000);
            _tls = tls;
            Window = AttesterTests.Window(fixture);
            SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(Window.Calldata.Span);
            Window.Calldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch with { Proofs = [[]] }));
            BlockHeader parent = Rlp.Decode<BlockHeader>(Window.Blocks[0].Witness.Headers.Single().ToByteArray())!;
            Anchor = new Begin { RollupId = 1, AnchorNumber = parent.Number, AnchorHash = ByteString.CopyFrom(parent.Hash!.Bytes), AnchorStateRoot = ByteString.CopyFrom(parent.StateRoot!.Bytes) };
        }

        internal static async Task<EndpointServer> Start(string fixture, WindowLimits? limits = null, bool tls = true)
        {
            EndpointServer server = new(fixture, limits, tls);
            try { await server.Start(fixture); return server; }
            catch { await server.DisposeAsync(); throw; }
        }

        private async Task Start(string fixture)
        {
            ISpecProvider specs = StatelessFixtures.ReadSpecProvider(fixture, "chain-config.json");
            EezSettlementContext context = SettlementFixtures.Context(fixture, 2);
            AttesterOptions options = new(new IPEndPoint(IPAddress.Loopback, 0), "", 1, context.VerificationKey, AttesterServer.AttesterKey.Address, context.ProofSystem,
                "", "", 2, _limits, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), _tls ? Tls.DirectoryPath : null);
            EezAttestationSigner signer = new(AttesterServer.AttesterKey);
            AttestationPipeline pipeline = new(specs, context, LimboLogs.Instance, EezChainRules.Rollup0);
            _runtime = StreamingRuntime.Load(options, specs, pipeline, signer, LimboLogs.Instance, EezChainRules.Rollup0);
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            _app = Program.Build(builder, options, _runtime);
            Admission = _app.Services.GetRequiredService<BackendAdmission>();
            await _app.StartAsync();
            Address = AddressOf(_app, _tls ? "https" : "http");
        }

        internal GrpcChannel Channel(X509Certificate2? certificate)
        {
            if (!_tls) return GrpcChannel.ForAddress(Address);
            HttpClientHandler handler = new();
            if (certificate is not null) handler.ClientCertificates.Add(certificate);
            string serverPin = TestTls.Fingerprint(Tls.Server);
            handler.ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer is not null && TestTls.Fingerprint(peer) == serverPin;
            return GrpcChannel.ForAddress(Address, new GrpcChannelOptions { HttpClient = new HttpClient(handler), DisposeHttpClient = true });
        }

        internal static Uri AddressOf(WebApplication app, string scheme) => new(app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single(address => address.StartsWith(scheme + ":", StringComparison.Ordinal)));

        public async ValueTask DisposeAsync()
        {
            try { if (_app is not null) await Program.StopAndDrain(_app, Admission); }
            finally { _runtime?.Dispose(); Tls.Dispose(); }
        }
    }
}
