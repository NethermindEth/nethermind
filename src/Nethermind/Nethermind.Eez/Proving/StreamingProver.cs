// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Address = Nethermind.Core.Address;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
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
        catch (RpcException e)
        {
            throw Failure(e, $"Prove {request.Finalize.FromBlock}-{request.Finalize.ToBlock}", token);
        }
    }

    internal static Exception Failure(RpcException e, string call, CancellationToken token) =>
        e.StatusCode == StatusCode.Cancelled && token.IsCancellationRequested
            ? new OperationCanceledException($"{call} was cancelled.", e, token)
            : new ProveException(Kind(e.StatusCode), $"{call}: {e.StatusCode} {e.Status.Detail}");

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

/// <summary>What one <c>prove.v2</c> session may carry, as its attester advertises.</summary>
/// <param name="Blocks">The most blocks a window holds.</param>
/// <param name="RequestBytes">The most bytes the frames of a session hold together.</param>
/// <param name="WitnessItems">The most witness items the blocks of a session hold together.</param>
/// <param name="MessageBytes">The most bytes one frame holds.</param>
internal readonly record struct SessionLimits(ulong Blocks, ulong RequestBytes, ulong WitnessItems, ulong MessageBytes)
{
    public static SessionLimits None => new(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue);

    /// <summary>The tightest limits of the attesters that answer; one that does not could not attest either.</summary>
    public static async Task<SessionLimits> Of(IEnumerable<IAttester> attesters, ILogger logger, CancellationToken token)
    {
        SessionLimits limits = None;
        foreach (IAttester candidate in attesters)
        {
            if (candidate is not StreamingAttester attester) continue;
            try
            {
                CapabilitiesResponse c = await attester.Capabilities(token);
                limits = new(Math.Min(limits.Blocks, c.MaxWindowBlocks), Math.Min(limits.RequestBytes, c.MaxRequestBytes),
                    Math.Min(limits.WitnessItems, c.MaxRequestWitnessItems), Math.Min(limits.MessageBytes, c.MaxMessageBytes));
            }
            catch (ProveException e)
            {
                if (logger.IsDebug) logger.Debug($"Attester {attester.ProofSystem} does not advertise its limits: {e.Message}");
            }
        }

        return limits;
    }
}

/// <summary>An attester behind <c>prove.v2</c>, signing RollupX windows.</summary>
/// <remarks>The capabilities are the ones the attester advertises, read once.</remarks>
internal sealed class StreamingAttester(GrpcChannel channel, Address proofSystem, Address signer) : IAttester, IDisposable
{
    /// <summary>The client's ceiling on a frame; the attester may advertise a lower one.</summary>
    private const int MaxRequestBytes = 1 << 30;
    /// <summary>The largest stream reply: a block's acknowledgement, the proof or a rejection.</summary>
    private const int MaxResponseBytes = 64 * 1024;

    private readonly StreamingProver _prover = new(new Prover.ProverClient(channel));
    private CapabilitiesResponse? _capabilities;

    public StreamingAttester(Uri endpoint, Address proofSystem, Address signer)
        : this(GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions { MaxSendMessageSize = MaxRequestBytes, MaxReceiveMessageSize = MaxResponseBytes }),
            proofSystem, signer)
    {
    }

    public Address ProofSystem => proofSystem;

    public Address Signer => signer;

    public async Task<byte[]> Prove(ProveRequest request, CancellationToken token)
    {
        RollupXEvidence evidence = request.RollupX ?? throw new ProveException(ProveFailureKind.Backend, "A prove.v2 attester needs RollupX evidence.");
        ByteString identity = (await Capabilities(token)).ValidationIdentity;
        Finalize finalize = new()
        {
            FromBlock = request.FromBlock,
            ToBlock = request.ToBlock,
            TerminalHash = evidence.Blocks[^1].Hash,
            Settlement = new SettlementInput { AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(request.Batch)), PostingContext = evidence.Posting },
        };
        foreach (byte[] blob in evidence.Sidecar.Blobs)
        {
            finalize.Settlement.Blobs.Add(UnsafeByteOperations.UnsafeWrap(blob));
        }

        Proof proof = await _prover.Prove(new StreamingProveRequest(evidence.Begin, evidence.Blocks, finalize), identity, token);
        return proof.Proof_.ToByteArray();
    }

    /// <exception cref="ProveException">The attester does not answer.</exception>
    internal async Task<CapabilitiesResponse> Capabilities(CancellationToken token)
    {
        try
        {
            return _capabilities ??= await _prover.Capabilities(token);
        }
        catch (RpcException e)
        {
            throw StreamingProver.Failure(e, "Capabilities", token);
        }
    }

    public void Dispose() => channel.Dispose();
}
