// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Eez.Prove.V2;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Proving;

/// <summary>A range to prove over <c>prove.v2</c>: the anchor, each block with its evidence, and the settlement.</summary>
internal sealed record StreamingProveRequest(Begin Begin, IReadOnlyList<BlockWitness> Blocks, Finalize Finalize);

/// <summary>A <c>prove.v2</c> client running the baseline flow: one stream per range, Begin, every Block, Finalize.</summary>
internal sealed class StreamingProver(Prover.ProverClient client)
{
    internal const string ValidationIdentityHeader = "eez-validation-identity-bin";

    public async Task<CapabilitiesResponse> Capabilities(CancellationToken token) =>
        await client.CapabilitiesAsync(new CapabilitiesRequest(), cancellationToken: token);

    /// <exception cref="ProveException">The prover rejected a frame or closed the stream without a proof.</exception>
    public async Task<Proof> Prove(StreamingProveRequest request, ByteString validationIdentity, CancellationToken token)
    {
        Metadata headers = new() { { ValidationIdentityHeader, validationIdentity.ToByteArray() } };
        using AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call = client.ProveStream(headers, cancellationToken: token);
        try
        {
            Session session = new(call);
            ServerFrame ready = await session.Send(new ClientFrame { Begin = request.Begin }, ServerFrame.KindOneofCase.Ready, token);
            session.Bind(ready);
            foreach (BlockWitness block in request.Blocks)
            {
                ServerFrame validated = await session.Send(new ClientFrame { Block = new Block { Data = block } }, ServerFrame.KindOneofCase.Validated, token);
                if (validated.Validated.Number != block.Number || validated.Validated.Hash != block.Hash)
                {
                    throw new ProveException(ProveFailureKind.Backend, $"The prover validated {validated.Validated.Number} instead of block {block.Number}.");
                }
            }

            ServerFrame proof = await session.Send(new ClientFrame { Finalize = request.Finalize }, ServerFrame.KindOneofCase.Proof, token);
            await call.RequestStream.CompleteAsync();
            return proof.Proof;
        }
        catch (RpcException e) when (!(e.StatusCode == StatusCode.Cancelled && token.IsCancellationRequested))
        {
            throw new ProveException(Kind(e.StatusCode), $"Prove {request.Finalize.FromBlock}-{request.Finalize.ToBlock}: {e.StatusCode} {e.Status.Detail}");
        }
    }

    private static ProveFailureKind Kind(StatusCode code) =>
        code is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Aborted or StatusCode.ResourceExhausted
            ? ProveFailureKind.Retryable
            : ProveFailureKind.Backend;

    private sealed class Session(AsyncDuplexStreamingCall<ClientFrame, ServerFrame> call)
    {
        private ByteString _id = ByteString.Empty;
        private ulong _epoch;
        private ulong _requestId;

        public void Bind(ServerFrame ready) => (_id, _epoch) = (ready.SessionId, ready.Epoch);

        public async Task<ServerFrame> Send(ClientFrame frame, ServerFrame.KindOneofCase expected, CancellationToken token)
        {
            frame.SessionId = _id;
            frame.Epoch = _epoch;
            frame.RequestId = ++_requestId;
            await call.RequestStream.WriteAsync(frame, token);
            if (!await call.ResponseStream.MoveNext(token))
            {
                throw new ProveException(ProveFailureKind.Retryable, $"The prover closed the stream awaiting {expected}.");
            }

            ServerFrame response = call.ResponseStream.Current;
            return response switch
            {
                { RequestId: var id } when id != frame.RequestId =>
                    throw new ProveException(ProveFailureKind.Backend, $"The prover answered request {id} instead of {frame.RequestId}."),
                { KindCase: ServerFrame.KindOneofCase.Rejected } =>
                    throw new ProveException(Kind((StatusCode)response.Rejected.Code), $"The prover rejected {frame.KindCase}: {(StatusCode)response.Rejected.Code} {response.Rejected.Message}"),
                _ when response.KindCase != expected =>
                    throw new ProveException(ProveFailureKind.Backend, $"The prover answered {frame.KindCase} with {response.KindCase}."),
                _ => response,
            };
        }
    }
}
