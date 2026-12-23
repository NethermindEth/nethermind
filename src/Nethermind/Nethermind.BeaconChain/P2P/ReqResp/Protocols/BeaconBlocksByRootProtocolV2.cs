// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.ReqResp.Protocols;

/// <summary>The eth2 <c>beacon_blocks_by_root</c> v2 protocol.</summary>
/// <remarks>
/// The listen side serves whichever requested blocks the local store has, skipping unknown roots.
/// The dial side recomputes each returned block's hash tree root and rejects blocks that were not asked for.
/// </remarks>
public sealed class BeaconBlocksByRootProtocolV2(BeaconChainSpec spec, BeaconChainStore store) : BlocksProtocolBase(spec),
    ISessionProtocol<Hash256[], IReadOnlyList<ForkedSignedBeaconBlock>>
{
    private const int MaxRequestLength = (int)MaxRequestBlocks * Hash256.Size;

    public string Id => "/eth2/beacon_chain/req/beacon_blocks_by_root/2/ssz_snappy";

    public async Task<IReadOnlyList<ForkedSignedBeaconBlock>> DialAsync(IChannel downChannel, ISessionContext context, Hash256[] request)
    {
        if (request.Length > (int)MaxRequestBlocks)
        {
            // Never trust an oversized ask on the wire: reject it before dialing rather than let the
            // listen side's fixed-size ReadRequestAsync bound be the only thing catching this.
            throw new ArgumentOutOfRangeException(nameof(request), request.Length, $"Cannot request more than {MaxRequestBlocks} block roots in a single request");
        }

        using RequestTiming.Exchange exchange = RequestTiming.Open(request);
        RequestTiming? timing = exchange.Timing;
        using ChannelStreamAdapter stream = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await WriteRequestAndEofAsync(downChannel, stream, BeaconBlocksByRootRequest.Encode(new BeaconBlocksByRootRequest { Roots = request }), RespTimeout, invocation);

        IReadOnlyList<ForkedSignedBeaconBlock> blocks = await ReadBlockChunksAsync(stream, request.Length, Id, timing: timing, invocation: invocation);
        HashSet<Hash256> requestedRoots = [.. request];
        foreach (ForkedSignedBeaconBlock block in blocks)
        {
            if (!requestedRoots.Remove(block.ComputeMessageRoot()))
            {
                RecordFailure(Id, ReqRespFailureReason.InvalidMessage);
                throw new Eth2ReqRespException("Peer responded with a block that was not requested");
            }
        }

        return blocks;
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

        using BoundedTimeout timeout = StartBoundedTimeout(RespTimeout, MaxBlocksResponseDuration, invocation);
        CancellationTokenSource cts = timeout.Cts;
        try
        {
            byte[] requestSsz = await inboundSlot.ReadRequestAsync(stream, MaxRequestLength, cts.Token, allowEmpty: true);
            BeaconBlocksByRootRequest request;
            try
            {
                BeaconBlocksByRootRequest.Decode(requestSsz, out request);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new Eth2ReqRespException($"Malformed blocks-by-root request: {e.Message}");
            }

            await ChargeRequestAsync(context, (ulong)(request.Roots?.Length ?? 0), MaxRequestBlocks, cts);

            foreach (Hash256 root in request.Roots ?? [])
            {
                if (store.TryGetStoredBlock(root, out StoredBlock block))
                {
                    await WriteBlockChunkAsync(stream, block.Slot, block.Ssz, cts);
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
