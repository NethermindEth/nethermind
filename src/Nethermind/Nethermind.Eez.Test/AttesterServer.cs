// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;

namespace Nethermind.Eez.Test;

/// <summary>
/// An in-process <c>prove.v1.Prover/ProveStream</c> server that acknowledges every block it is sent and signs a recorded
/// window's reference public inputs hash with the devnet attester key.
/// </summary>
internal sealed class AttesterServer(WebApplication app, GrpcChannel channel, AttesterServer.RecordedProver prover) : IAsyncDisposable
{
    public static readonly PrivateKey AttesterKey = new("59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d");

    public GrpcChannel Channel { get; } = channel;

    public RecordedProver Prover { get; } = prover;

    public static async Task<AttesterServer> Start(string fixture)
    {
        ValueHash256 publicInputs = new(StatelessFixtures.ReadJson(fixture, "oracle.json").GetProperty("public_inputs_hash").GetString()!);
        RecordedProver prover = new(publicInputs);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(prover);
        builder.Services.AddSingleton<IServiceMethodProvider<RecordedProver>, V1Methods>();
        WebApplication app = builder.Build();
        app.MapGrpcService<RecordedProver>();
        await app.StartAsync();
        GrpcChannel channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = app.GetTestServer().CreateHandler() });
        return new AttesterServer(app, channel, prover);
    }

    public async ValueTask DisposeAsync()
    {
        Channel.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    internal sealed class RecordedProver(ValueHash256 publicInputs)
    {
        public List<ClientFrame> Frames { get; } = [];

        public List<string> Methods { get; } = [];

        public List<bool> IdentityHeaders { get; } = [];

        public async Task ProveStream(IAsyncStreamReader<ClientFrame> requests, IServerStreamWriter<ServerFrame> responses, ServerCallContext context)
        {
            Methods.Add(context.Method);
            IdentityHeaders.Add(context.RequestHeaders.Get(StreamingProver.ValidationIdentityHeader) is not null);
            ByteString sessionId = ByteString.CopyFrom(new byte[32]);
            while (await requests.MoveNext(context.CancellationToken))
            {
                ClientFrame frame = requests.Current;
                Frames.Add(frame);
                ServerFrame response = frame.KindCase switch
                {
                    ClientFrame.KindOneofCase.Begin => new ServerFrame
                    {
                        Ready = new Ready { ValidatedThrough = frame.Begin.AnchorNumber, ValidatedHash = frame.Begin.AnchorHash },
                    },
                    ClientFrame.KindOneofCase.Block => new ServerFrame { Validated = new Validated { Number = frame.Block.Data.Number, Hash = frame.Block.Data.Hash } },
                    _ => new ServerFrame
                    {
                        Proof = new Proof
                        {
                            PublicInputsHash = ByteString.CopyFrom(publicInputs.Bytes),
                            Proof_ = ByteString.CopyFrom(new EezAttestationSigner(AttesterKey).Sign(publicInputs)),
                        }
                    },
                };
                response.RequestId = frame.RequestId;
                response.SessionId = sessionId;
                response.Epoch = 1;
                await responses.WriteAsync(response);
            }
        }
    }

    private sealed class V1Methods : IServiceMethodProvider<RecordedProver>
    {
        private static readonly Method<ClientFrame, ServerFrame> ProveStream = new(MethodType.DuplexStreaming, "prove.v1.Prover", "ProveStream",
            Marshallers.Create(static (ClientFrame frame) => frame.ToByteArray(), ClientFrame.Parser.ParseFrom),
            Marshallers.Create(static (ServerFrame frame) => frame.ToByteArray(), ServerFrame.Parser.ParseFrom));

        public void OnServiceMethodDiscovery(ServiceMethodProviderContext<RecordedProver> context) =>
            context.AddDuplexStreamingMethod(ProveStream, [], static (prover, requests, responses, call) => prover.ProveStream(requests, responses, call));
    }
}
