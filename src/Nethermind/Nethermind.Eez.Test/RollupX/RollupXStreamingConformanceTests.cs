// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Serialization.Rlp;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using NUnit.Framework;
using ProverV2 = Nethermind.Eez.Prove.V2.Prover;
using PostBatch = Nethermind.Eez.Execution.Settlement.PostBatch;

namespace Nethermind.Eez.Test.RollupX;

[NonParallelizable]
public partial class RollupXStreamingConformanceTests
{
    private static string DirectoryPath => RollupXRecordedExecutionTests.SelectDirectory(
        Environment.GetEnvironmentVariable("EEZ_ROLLUPX_EXECUTION_VECTOR_DIR"), Environment.GetEnvironmentVariable("EEZ_REQUIRE_UPSTREAM_VECTORS") == "true", "rollupx/streaming-v2");

    [TestCaseSource(nameof(Cases))]
    public async Task ProveStream_OriginalUpstreamTranscript_ReturnsExpectedFrames(string name)
    {
        using JsonDocument document = RollupXRecordedExecutionTests.ReadSelected(DirectoryPath, name);
        JsonElement scenario = document.RootElement;
        await using RollupXStreamingServer server = await RollupXStreamingServer.Start(DirectoryPath, scenario);
        using GrpcChannel channel = server.Channel();
        ProverV2.ProverClient client = new(channel);
        Address attester = new(scenario.GetProperty("oracle").GetProperty("attester").GetString()!);
        Nethermind.Eez.Prove.V2.CapabilitiesResponse capabilities = await client.CapabilitiesAsync(new Nethermind.Eez.Prove.V2.CapabilitiesRequest());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.OperationsTag, Is.EqualTo(1));
            Assert.That(capabilities.ProfileId, Is.EqualTo(2));
            Assert.That(capabilities.ValidationIdentity, Is.EqualTo(server.ExpectedValidationIdentity),
                "published identity must bind the exact selected fixture deployment and independently encoded preimage");
            Assert.That(capabilities.MaxWindowBlocks, Is.EqualTo(scenario.GetProperty("server_profile").GetProperty("max_window_blocks").GetUInt64()));
        }
        await Replay(client, scenario, attester, validationIdentity: server.ExpectedValidationIdentity);
        await server.Admission.WaitUntilIdle();
    }

    [TestCase("lookup", TestName = "Finalize_FalseLookup_DoesNotReturnProof")]
    [TestCase("anchor", TestName = "Finalize_FalseSettlementAnchor_DoesNotReturnProof")]
    public async Task Finalize_FalseSettlementClaim_DoesNotReturnProof(string change)
    {
        using JsonDocument document = RollupXRecordedExecutionTests.ReadSelected(DirectoryPath, "baseline-lookup.json");
        await using RollupXStreamingServer server = await RollupXStreamingServer.Start(DirectoryPath, document.RootElement);
        using GrpcChannel channel = server.Channel();
        Address attester = new(document.RootElement.GetProperty("oracle").GetProperty("attester").GetString()!);
        await Replay(new ProverV2.ProverClient(channel), document.RootElement, attester,
            settlement => MutateSettlement(settlement, change), StatusCode.FailedPrecondition, server.ExpectedValidationIdentity);
        await server.Admission.WaitUntilIdle();
    }

    [Test]
    public async Task ProveStream_NinthConnection_IsResourceExhaustedWhileCapabilitiesStillServe()
    {
        using JsonDocument document = RollupXRecordedExecutionTests.ReadSelected(DirectoryPath, "baseline-lookup.json");
        await using RollupXStreamingServer server = await RollupXStreamingServer.Start(DirectoryPath, document.RootElement);
        ClientFrame begin = document.RootElement.GetProperty("events").EnumerateArray()
            .Where(static item => item.GetProperty("direction").GetString() == "client")
            .Select(static item => ClientFrame.Parser.ParseFrom(Convert.FromHexString(item.GetProperty("protobuf_hex").GetString()!)))
            .First(static frame => frame.Begin is not null);
        Metadata headers = new() { { StreamingIdentity.ValidationIdentityHeader, server.ExpectedValidationIdentity.ToByteArray() } };
        List<GrpcChannel> channels = [];
        List<AsyncDuplexStreamingCall<ClientFrame, ServerFrame>> calls = [];
        try
        {
            AsyncDuplexStreamingCall<ClientFrame, ServerFrame> Open()
            {
                GrpcChannel channel = server.Channel();
                channels.Add(channel);
                AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = new ProverV2.ProverClient(channel).ProveStream(new CallOptions(headers, DateTime.UtcNow.AddMinutes(1)));
                calls.Add(call);
                return call;
            }
            for (int i = 0; i < RollupXProvingProfile.Instance.MaxStreams; i++)
            {
                AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = Open();
                await call.RequestStream.WriteAsync(begin);
                Assert.That(await call.ResponseStream.MoveNext() && call.ResponseStream.Current.Ready is not null, Is.True, $"stream {i} is admitted on its own connection");
            }
            AsyncDuplexStreamingCall<ClientFrame, ServerFrame> extra = Open();
            RpcException refused = (await Assert.ThrowsAsync<RpcException>(async () => await extra.ResponseStream.MoveNext()))!;
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCode.ResourceExhausted), "the stream cap answers in gRPC, not by refusing the TCP connection");
            GrpcChannel probe = server.Channel();
            channels.Add(probe);
            Nethermind.Eez.Prove.V2.CapabilitiesResponse capabilities = await new ProverV2.ProverClient(probe).CapabilitiesAsync(new Nethermind.Eez.Prove.V2.CapabilitiesRequest());
            Assert.That(capabilities.ValidationIdentity, Is.EqualTo(server.ExpectedValidationIdentity), "discovery still works while every stream slot is busy");
        }
        finally
        {
            foreach (AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call in calls) call.Dispose();
            foreach (GrpcChannel channel in channels) channel.Dispose();
        }
        await server.Admission.WaitUntilIdle();
    }

    [TestCase(false, TestName = "CompareFrame_ChangedProofDigest_IsRejected")]
    [TestCase(true, TestName = "CompareFrame_WrongProofSigner_IsRejected")]
    public void CompareFrame_ChangedIndependentProofOracle_IsRejected(bool wrongSigner)
    {
        using JsonDocument document = RollupXRecordedExecutionTests.ReadSelected(DirectoryPath, "baseline-lookup.json");
        ServerFrame expected = RecordedProof(document.RootElement);
        Address attester = new(document.RootElement.GetProperty("oracle").GetProperty("attester").GetString()!);
        Dictionary<ByteString, ByteString> sessions = new() { [expected.SessionId] = expected.SessionId };
        Dictionary<(ByteString, ulong), ulong> epochs = new() { [(expected.SessionId, expected.Epoch)] = expected.Epoch };
        Assert.That(() => StreamingConformanceTests.CompareFrame(expected, expected.Clone(), sessions, epochs, attester, "recorded proof"),
            Throws.Nothing, "precondition: the captured proof satisfies its independent digest and signer oracle");
        ServerFrame actual = expected.Clone();
        if (wrongSigner) attester = TestItem.AddressA;
        else actual.Proof.PublicInputsHash = ByteString.CopyFrom(TestItem.KeccakA.Bytes);
        Assert.That(() => StreamingConformanceTests.CompareFrame(expected, actual, sessions, epochs, attester, "corrupted proof"),
            Throws.TypeOf<AssertionException>(), "the comparator cannot learn expected proof output from the server");
    }

    private static ServerFrame RecordedProof(JsonElement scenario) => scenario.GetProperty("events").EnumerateArray()
        .Where(static item => item.GetProperty("direction").GetString() == "server")
        .Select(static item => ServerFrame.Parser.ParseFrom(Convert.FromHexString(item.GetProperty("protobuf_hex").GetString()!)))
        .Single(static frame => frame.Proof is not null);

    private static IEnumerable<TestCaseData> Cases()
    {
        using JsonDocument provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryPath, "provenance.json")));
        string[] cases = provenance.RootElement.GetProperty("cases").EnumerateArray().Select(static item => item.GetString()!).ToArray();
        Assert.That(cases, Has.Length.EqualTo(29).And.Unique, "a changed upstream case inventory needs an explicit coverage review");
        foreach (string name in cases)
        {
            using JsonDocument document = RollupXRecordedExecutionTests.ReadSelected(DirectoryPath, name);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(document.RootElement.GetProperty("format").GetInt32(), Is.EqualTo(2), "format changes require an explicit replay adapter");
                Assert.That(document.RootElement.GetProperty("case").GetString() + ".json", Is.EqualTo(name), "every selected case retains its identity");
            }
            yield return new TestCaseData(name).SetName("ProveStream_RollupX_Upstream_" + Path.GetFileNameWithoutExtension(name));
        }
    }

    private static async Task Replay(ProverV2.ProverClient client, JsonElement scenario, Address attester,
        Action<SettlementInput>? mutate = null, StatusCode? rejectedProof = null, ByteString? validationIdentity = null)
    {
        Dictionary<int, AsyncDuplexStreamingCall<ClientFrame, ServerFrame>> streams = [];
        Dictionary<ByteString, ByteString> sessions = [];
        Dictionary<(ByteString Id, ulong Epoch), ulong> epochs = [];
        Dictionary<int, StatusCode> terminal = [];
        int proofs = 0;
        int rejections = 0;
        int index = 0;
        AsyncDuplexStreamingCall<ClientFrame, ServerFrame> Open(int transport)
        {
            Metadata? headers = validationIdentity is null ? null : new Metadata
            {
                { StreamingIdentity.ValidationIdentityHeader, validationIdentity.ToByteArray() }
            };
            AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = client.ProveStream(new CallOptions(headers, deadline: DateTime.UtcNow.AddMinutes(2)));
            streams.Add(transport, call);
            return call;
        }
        try
        {
            foreach (JsonElement item in scenario.GetProperty("events").EnumerateArray())
            {
                int transport = item.GetProperty("transport").GetInt32();
                string? direction = item.GetProperty("direction").GetString();
                string context = $"{scenario.GetProperty("case").GetString()} event {index++}, transport {transport}, {direction}";
                switch (direction)
                {
                    case "client":
                        ClientFrame request = ClientFrame.Parser.ParseFrom(Convert.FromHexString(item.GetProperty("protobuf_hex").GetString()!));
                        if (request.Finalize is not null) mutate?.Invoke(request.Finalize.Settlement);
                        if (!request.SessionId.IsEmpty)
                        {
                            if (epochs.TryGetValue((request.SessionId, request.Epoch), out ulong epoch)) request.Epoch = epoch;
                            if (sessions.TryGetValue(request.SessionId, out ByteString? id)) request.SessionId = id;
                        }
                        if (!streams.TryGetValue(transport, out AsyncDuplexStreamingCall<ClientFrame, ServerFrame>? outbound)) outbound = Open(transport);
                        await outbound.RequestStream.WriteAsync(request);
                        break;
                    case "server":
                        ServerFrame expected = ServerFrame.Parser.ParseFrom(Convert.FromHexString(item.GetProperty("protobuf_hex").GetString()!));
                        Assert.That(await streams[transport].ResponseStream.MoveNext(), Is.True, context + ": a correlated response is required");
                        ServerFrame actual = streams[transport].ResponseStream.Current.Clone();
                        if (expected.Proof is not null && rejectedProof is { } rejection)
                        {
                            using (Assert.EnterMultipleScope())
                            {
                                Assert.That(actual.Proof, Is.Null, context + ": untrusted evidence must not return a signature");
                                Assert.That(actual.Rejected, Is.Not.Null, context + ": the real finalizer must reject");
                                Assert.That((actual.RequestId, actual.Rejected.Code), Is.EqualTo((expected.RequestId, (int)rejection)), context);
                            }
                            rejections++;
                            await streams[transport].RequestStream.CompleteAsync();
                        }
                        else StreamingConformanceTests.CompareFrame(expected, actual, sessions, epochs, attester, context);
                        if (actual.Proof is not null) proofs++;
                        break;
                    case "half_close": await streams[transport].RequestStream.CompleteAsync(); break;
                    case "disconnect": streams[transport].Dispose(); streams.Remove(transport); break;
                    case "rpc_open_error":
                        AsyncDuplexStreamingCall<ClientFrame, ServerFrame> opening = Open(transport);
                        RpcException admission = (await Assert.ThrowsAsync<RpcException>(async () => await opening.ResponseStream.MoveNext()))!;
                        Assert.That((int)admission.StatusCode, Is.EqualTo(item.GetProperty("code").GetInt32()), context + ": RPC admission status is unchanged");
                        opening.Dispose();
                        streams.Remove(transport);
                        break;
                    case "rpc_error":
                        RpcException error = (await Assert.ThrowsAsync<RpcException>(async () => await streams[transport].ResponseStream.MoveNext()))!;
                        Assert.That((int)error.StatusCode, Is.EqualTo(item.GetProperty("code").GetInt32()), context + ": transport error code is unchanged");
                        terminal.Add(transport, error.StatusCode);
                        break;
                    case "eof":
                        if (terminal.Remove(transport, out StatusCode status))
                            Assert.That(streams[transport].GetStatus().StatusCode, Is.EqualTo(status), context + ": the observed error is terminal");
                        else Assert.That(await streams[transport].ResponseStream.MoveNext(), Is.False, context + ": no response may follow EOF");
                        streams[transport].Dispose();
                        streams.Remove(transport);
                        break;
                    default: throw new InvalidOperationException(context + ": unsupported event direction");
                }
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(streams, Is.Empty, "every recorded transport reaches EOF, disconnect or RPC admission failure");
                Assert.That(rejections, Is.EqualTo(rejectedProof is null ? 0 : scenario.GetProperty("expected_proofs").GetInt32()));
                Assert.That(proofs, Is.EqualTo(rejectedProof is null ? scenario.GetProperty("expected_proofs").GetInt32() : 0), "every original proof oracle is exercised");
            }
        }
        finally { foreach (AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call in streams.Values) call.Dispose(); }
    }

    private static void MutateSettlement(SettlementInput input, string change)
    {
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(input.AbiCalldata.Span);
        if (change == "anchor") batch.Entries[0] = batch.Entries[0] with { Success = false };
        else
        {
            byte[] logical = new byte[input.Blobs.Count * BlobStream.DataBytesPerBlob];
            for (int i = 0; i < input.Blobs.Count; i++)
                BlobStream.Unpack(input.Blobs[i].Span, logical.AsSpan(i * BlobStream.DataBytesPerBlob, BlobStream.DataBytesPerBlob));
            NativeStream stream = NativeStream.Decode(logical, 1);
            int index = Array.FindIndex(stream.Messages, static message => message is StreamMessage.Return);
            StreamMessage.Return result = (StreamMessage.Return)stream.Messages[index];
            Assert.That(result.Success, Is.False, "precondition: this is a non-applying lookup observation");
            stream.Messages[index] = result with { ReturnData = new byte[] { 0x45 } };
            batch.Entries[1] = batch.Entries[1] with { ReturnData = [0x45] };
            input.Blobs.Clear();
            input.Blobs.AddRange(BlobStream.Pack(NativeStream.Encode(1, stream.Operations.Span, stream.Messages)).Select(static blob => ByteString.CopyFrom(blob)));
        }
        input.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
    }
}
