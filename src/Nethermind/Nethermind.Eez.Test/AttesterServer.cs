// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove;

namespace Nethermind.Eez.Test;

/// <summary>An in-process unary prover that signs a recorded window's reference public inputs hash with the devnet attester key.</summary>
internal sealed class AttesterServer : IAsyncDisposable
{
    public static readonly PrivateKey AttesterKey = new("59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d");

    private readonly WebApplication _app;

    private AttesterServer(WebApplication app, GrpcChannel channel)
    {
        _app = app;
        Channel = channel;
    }

    public GrpcChannel Channel { get; }

    public static async Task<AttesterServer> Start(string fixture)
    {
        ValueHash256 publicInputs = new(StatelessFixtures.ReadJson(fixture, "oracle.json").GetProperty("public_inputs_hash").GetString()!);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(new RecordedProver(publicInputs));
        WebApplication app = builder.Build();
        app.MapGrpcService<RecordedProver>();
        await app.StartAsync();
        GrpcChannel channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = app.GetTestServer().CreateHandler() });
        return new AttesterServer(app, channel);
    }

    public async ValueTask DisposeAsync()
    {
        Channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private sealed class RecordedProver(ValueHash256 publicInputs) : Prover.ProverBase
    {
        public override async Task<ProveResponse> Prove(IAsyncStreamReader<ProveChunk> requestStream, ServerCallContext context)
        {
            while (await requestStream.MoveNext(context.CancellationToken))
            {
            }

            return new ProveResponse
            {
                PublicInputsHash = ByteString.CopyFrom(publicInputs.Bytes),
                Signature = ByteString.CopyFrom(new EezAttestationSigner(AttesterKey).Sign(publicInputs)),
            };
        }
    }
}
