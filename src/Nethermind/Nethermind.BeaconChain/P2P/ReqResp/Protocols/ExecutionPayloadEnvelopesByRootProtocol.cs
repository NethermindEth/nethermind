// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.ReqResp.Protocols;

/// <summary>The Gloas <c>execution_payload_envelopes_by_root</c> v1 protocol.</summary>
/// <remarks>
/// The listen side serves whichever requested roots the local <see cref="IExecutionPayloadEnvelopePool"/>
/// has, which holds verified envelopes only. The dial side rejects an envelope whose beacon block root was not requested.
/// </remarks>
public sealed class ExecutionPayloadEnvelopesByRootProtocol(BeaconChainSpec spec, IExecutionPayloadEnvelopePool pool) : ExecutionPayloadEnvelopesProtocolBase(spec),
    ISessionProtocol<Hash256[], IReadOnlyList<SignedExecutionPayloadEnvelope>>
{
    private const int MaxRequestLength = (int)MaxRequestPayloads * Hash256.Size;

    public string Id => "/eth2/beacon_chain/req/execution_payload_envelopes_by_root/1/ssz_snappy";

    public async Task<IReadOnlyList<SignedExecutionPayloadEnvelope>> DialAsync(IChannel downChannel, ISessionContext context, Hash256[] request)
    {
        if (request.Length > (int)MaxRequestPayloads)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Length, $"Cannot request more than {MaxRequestPayloads} beacon block roots in a single request");
        }

        using RequestTiming.Exchange exchange = RequestTiming.Open(request);
        RequestTiming? timing = exchange.Timing;
        using ChannelStreamAdapter stream = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await WriteRequestAndEofAsync(downChannel, stream, ExecutionPayloadEnvelopeRoots.Encode(new ExecutionPayloadEnvelopeRoots { Roots = request }), RespTimeout, invocation);

        IReadOnlyList<SignedExecutionPayloadEnvelope> envelopes = await ReadEnvelopeChunksAsync(stream, request.Length, Id, timing: timing, invocation: invocation);
        HashSet<Hash256> requestedRoots = [.. request];
        foreach (SignedExecutionPayloadEnvelope envelope in envelopes)
        {
            if (!requestedRoots.Remove(envelope.Message!.BeaconBlockRoot!))
            {
                RecordFailure(Id, ReqRespFailureReason.InvalidMessage);
                throw new Eth2ReqRespException("Peer responded with an execution payload envelope that was not requested");
            }
        }

        return envelopes;
    }

    public async Task ListenAsync(IChannel downChannel, ISessionContext context)
    {
        using ChannelStreamAdapter stream = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await using InboundRequest? inboundSlot = TryEnterInbound(context, Id);
        if (inboundSlot is null)
        {
            using CancellationTokenSource refusal = StartTimeout(TtfbTimeout, invocation);
            await ReqRespFraming.WriteErrorChunkAsync(stream, ReqRespFraming.ResponseCode.RateLimited, "Too many concurrent requests", refusal.Token);
            return;
        }

        using BoundedTimeout timeout = StartBoundedTimeout(RespTimeout, MaxEnvelopesResponseDuration, invocation);
        CancellationTokenSource cts = timeout.Cts;
        try
        {
            byte[] requestSsz = await inboundSlot.ReadRequestAsync(stream, MaxRequestLength, cts.Token, allowEmpty: true);
            ExecutionPayloadEnvelopeRoots request;
            try
            {
                ExecutionPayloadEnvelopeRoots.Decode(requestSsz, out request);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new Eth2ReqRespException($"Malformed execution-payload-envelopes-by-root request: {e.Message}");
            }

            await ChargeRequestAsync(context, (ulong)(request.Roots?.Length ?? 0), MaxRequestPayloads, cts);

            foreach (Hash256 root in request.Roots ?? [])
            {
                if (pool.TryGet(root, out SignedExecutionPayloadEnvelope? envelope))
                {
                    await WriteEnvelopeChunkAsync(stream, envelope!, cts);
                }
            }
        }
        catch (Eth2ReqRespException e)
        {
            RecordRefusal(Id, e.ResponseCode);
            await ReqRespFraming.WriteErrorChunkAsync(stream, e.ResponseCode, e.Message, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (!invocation.IsCancellationRequested) RecordFailure(Id, ReqRespFailureReason.Timeout);
        }
    }
}
