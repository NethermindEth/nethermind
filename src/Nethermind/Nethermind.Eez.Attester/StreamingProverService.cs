// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;

namespace Nethermind.Eez.Attester;

internal sealed class StreamingProverService(StreamingIdentity identity, StreamingTransport transport, StreamingCapabilities? capabilities = null) : Prover.ProverBase
{
    public override Task<CapabilitiesResponse> Capabilities(CapabilitiesRequest request, ServerCallContext context)
    {
        _ = identity.Authenticate(context);
        return Task.FromResult(capabilities?.Read() ?? throw new RpcException(new Status(StatusCode.Unimplemented, "capabilities unavailable")));
    }

    public override Task ProveStream(IAsyncStreamReader<ClientFrame> requestStream, IServerStreamWriter<ServerFrame> responseStream,
        ServerCallContext context)
    {
        string owner = identity.Authenticate(context);
        StreamingIdentity.RequireMatchingValidationIdentity(context.RequestHeaders, capabilities?.RequiredStreamIdentity);
        return transport.Run(requestStream, responseStream, owner, context.CancellationToken,
            context.Method == StreamingServiceMethods.Rollup0Path ? "prove.v1" : "prove.v2");
    }
}

internal sealed class StreamingServiceMethods : IServiceMethodProvider<StreamingProverService>
{
    internal const string Rollup0Path = "/prove.v1.Prover/ProveStream";
    private static readonly Method<ClientFrame, ServerFrame> Rollup0 = new(MethodType.DuplexStreaming,
        "prove.v1.Prover", "ProveStream", CreateMarshaller(ClientFrame.Parser), CreateMarshaller(ServerFrame.Parser));

    public void OnServiceMethodDiscovery(ServiceMethodProviderContext<StreamingProverService> context) =>
        context.AddDuplexStreamingMethod(Rollup0, [], static (service, input, output, call) => service.ProveStream(input, output, call));

    private static Marshaller<T> CreateMarshaller<T>(MessageParser<T> parser) where T : class, IMessage<T> =>
        Marshallers.Create<T>(static (message, context) =>
        {
            context.SetPayloadLength(message.CalculateSize());
            message.WriteTo(context.GetBufferWriter());
            context.Complete();
        }, context => parser.ParseFrom(context.PayloadAsReadOnlySequence()));
}

internal sealed class StreamingCapabilities(ByteString? identity, AttesterOptions options)
{
    internal ByteString? RequiredStreamIdentity => identity;

    internal CapabilitiesResponse Read()
    {
        if (identity is null) throw new RpcException(new Status(StatusCode.Unimplemented, "capabilities unavailable"));
        return new CapabilitiesResponse
        {
            OperationsTag = (uint)OperationsVersion.V1,
            ProfileId = 2,
            ValidationIdentity = identity,
            MaxWindowBlocks = (ulong)options.Limits.MaxBlocks,
            MaxRequestBytes = (ulong)options.Limits.MaxBytes,
            MaxRequestWitnessItems = (ulong)options.Limits.MaxWitnessItems,
            MaxMessageBytes = (ulong)options.Limits.MaxMessageBytes,
            StreamIdleTimeoutMillis = (ulong)options.StreamIdleTimeout.TotalMilliseconds,
            RequestTimeoutMillis = (ulong)options.RequestTimeout.TotalMilliseconds,
        };
    }
}
