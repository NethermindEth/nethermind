// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P.ReqResp.Protocols;

/// <summary>The Fulu <c>data_column_sidecars_by_range</c> v1 protocol, dialable for Fulu or Gloas-shaped sidecars.</summary>
/// <remarks>
/// The listen side serves custodied columns of either fork from the local <see cref="DataColumnSidecarPool"/>,
/// skipping slots or columns it does not hold; unreadable held columns at or above the servable floor end the reply with
/// a <c>ServerError</c> (fulu/p2p-interface.md, DataColumnSidecarsByRange). It serves only the block <see cref="BeaconChainStore"/>
/// records as canonical at each slot, since fulu/p2p-interface.md requires the response to follow the
/// responder's view of the current fork choice; a competing block's columns are never served.
/// The dial side validates per-chunk fork-digest context
/// bytes (in the shared base) and that every returned sidecar's slot and column were actually asked for.
/// A Gloas dial's window must lie wholly in Gloas epochs.
/// With a <see cref="SlotClock"/>, a request whose part inside <c>data_column_serve_range</c> starts below
/// <see cref="DataColumnSidecarPool.EarliestCompletelyServableSlot"/> is answered <c>ResourceUnavailable</c>,
/// as fulu/p2p-interface.md asks of a peer unable to reply within that range; without one, no range is checked.
/// </remarks>
public sealed class DataColumnSidecarsByRangeProtocol(BeaconChainSpec spec, DataColumnSidecarPool pool, BeaconChainStore store, SlotClock? clock = null) : DataColumnSidecarsProtocolBase(spec),
    ISessionProtocol<DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest>, ForkedDataColumnSidecars>
{
    /// <summary>Fixed part (2 x Uint64 + a 4-byte list offset) plus the variable columns list, bounded by NUMBER_OF_COLUMNS: an upper bound for framing, not an exact length (the columns list may be shorter).</summary>
    private const int MaxRequestLength = 2 * sizeof(ulong) + 4 + Eip7594DasConstants.NumberOfColumns * sizeof(ulong);

    /// <summary>Time allowed for one expected chunk, on top of the first-byte allowance.</summary>
    private static readonly TimeSpan PerChunkAllowance = TimeSpan.FromMilliseconds(250);

    /// <summary>Not a spec constant: bounds how long the scaled budget of one by-range reply can grow.</summary>
    private static readonly TimeSpan MaxResponseBudget = TimeSpan.FromMinutes(2);

    public string Id => "/eth2/beacon_chain/req/data_column_sidecars_by_range/1/ssz_snappy";

    /// <exception cref="ArgumentOutOfRangeException">The columns are empty or too many; or, for a Gloas dial, the window is empty, runs past the last slot or starts before the Gloas fork.</exception>
    public async Task<ForkedDataColumnSidecars> DialAsync(IChannel downChannel, ISessionContext context, DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest> dial)
    {
        using RequestTiming.Exchange exchange = RequestTiming.Open(dial.Request);
        RequestTiming? timing = exchange.Timing;
        return dial.Gloas
            ? new ForkedDataColumnSidecars([], await DialGloasAsync(downChannel, dial.Request, timing, context))
            : new ForkedDataColumnSidecars(await DialFuluAsync(downChannel, dial.Request, dial.OnSidecar, timing, context), []);
    }

    private async Task<IReadOnlyList<DataColumnSidecar>> DialFuluAsync(IChannel downChannel, DataColumnSidecarsByRangeRequest request, Action<DataColumnSidecar>? onSidecar, RequestTiming? timing, ISessionContext context)
    {
        int requestedColumns = ValidateRequestedColumns(request.Columns, nameof(request));

        using ChannelStreamAdapter stream = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await WriteRequestAndEofAsync(downChannel, stream, DataColumnSidecarsByRangeRequest.Encode(request), RespTimeout, invocation);

        HashSet<ulong> requestedColumnSet = [.. request.Columns!];
        return await ReadSidecarChunksAsync(
            stream,
            MaxSidecars(request.Count, requestedColumns),
            Id,
            ResponseBudget(request.Count, requestedColumns, TtfbTimeout + RespTimeout),
            sidecar =>
            {
                ThrowIfNotRequested(request.StartSlot, request.Count, requestedColumnSet, sidecar.SignedBlockHeader!.Message!.Slot, sidecar.Index);
                onSidecar?.Invoke(sidecar);
            },
            timing,
            invocation);
    }

    /// <summary>
    /// How long a by-range reply of up to <paramref name="slots"/> x <paramref name="columns"/> chunks may take end to end: the
    /// first-byte allowance plus a per-chunk allowance, so a slow peer that keeps delivering is not cut by a per-slot guess.
    /// </summary>
    /// <remarks>Each chunk must still arrive within the per-chunk read timeout, so a stalled peer is cut long before this.</remarks>
    internal static TimeSpan ResponseBudget(ulong slots, int columns, TimeSpan? initialTimeout = null)
    {
        ulong bounded = Math.Min(slots, BlocksProtocolBase.MaxRequestBlocks);
        ulong chunks = bounded * (ulong)Math.Max(columns, 0);
        ulong maxChunks = (ulong)(MaxResponseBudget.Ticks / PerChunkAllowance.Ticks);
        TimeSpan scaled = TimeSpan.FromTicks((long)Math.Min(chunks, maxChunks) * PerChunkAllowance.Ticks);
        TimeSpan perSlotFloor = TimeSpan.FromSeconds(bounded);
        TimeSpan budget = (initialTimeout ?? (DefaultTtfbTimeout + DefaultRespTimeout)) + (scaled > perSlotFloor ? scaled : perSlotFloor);
        return budget < MaxResponseBudget ? budget : MaxResponseBudget;
    }

    private async Task<IReadOnlyList<DataColumnSidecarGloas>> DialGloasAsync(IChannel downChannel, DataColumnSidecarsByRangeRequest request, RequestTiming? timing, ISessionContext context)
    {
        int requestedColumns = ValidateRequestedColumns(request.Columns, nameof(request));
        if (request.Count == 0 || request.Count - 1 > ulong.MaxValue - request.StartSlot || !Spec.IsGloasSlot(request.StartSlot))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.StartSlot, $"The window of {request.Count} slots from slot {request.StartSlot} must be non-empty and lie wholly in Gloas epochs");
        }

        using ChannelStreamAdapter stream = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await WriteRequestAndEofAsync(downChannel, stream, DataColumnSidecarsByRangeRequest.Encode(request), RespTimeout, invocation);

        IReadOnlyList<DataColumnSidecarGloas> sidecars = await ReadGloasSidecarChunksAsync(stream, MaxSidecars(request.Count, requestedColumns), Id, timing: timing, invocation: invocation);

        HashSet<ulong> requestedColumnSet = [.. request.Columns!];
        foreach (DataColumnSidecarGloas sidecar in sidecars)
        {
            ThrowIfNotRequested(request.StartSlot, request.Count, requestedColumnSet, sidecar.Slot, sidecar.Index);
        }

        return sidecars;
    }

    // Never trust an oversized/empty ask on the wire: reject it before dialing rather than
    // let the listen side's fixed-size ReadRequestAsync bound be the only thing catching this.
    private static int ValidateRequestedColumns(ulong[]? columns, string paramName)
    {
        int requestedColumns = columns?.Length ?? 0;
        if (requestedColumns == 0 || requestedColumns > Eip7594DasConstants.NumberOfColumns)
        {
            throw new ArgumentOutOfRangeException(paramName, requestedColumns, $"Columns must be 1..{Eip7594DasConstants.NumberOfColumns}");
        }

        return requestedColumns;
    }

    // fulu/p2p-interface.md caps the reply at compute_max_request_data_column_sidecars() sidecars, not at MAX_REQUEST_BLOCKS slots.
    private static int MaxSidecars(ulong count, int requestedColumns) =>
        (int)Math.Min(MaxRequestDataColumnSidecars, Math.Min(count, MaxRequestDataColumnSidecars) * (ulong)requestedColumns);

    private void ThrowIfNotRequested(ulong startSlot, ulong count, HashSet<ulong> requestedColumns, ulong slot, ulong column)
    {
        if (slot < startSlot || slot - startSlot >= count || !requestedColumns.Contains(column))
        {
            RecordFailure(Id, ReqRespFailureReason.InvalidMessage);
            throw new Eth2ReqRespException($"Data column sidecar at slot {slot} index {column} outside the requested range or columns");
        }
    }

    public async Task ListenAsync(IChannel downChannel, ISessionContext context)
    {
        using ChannelStreamAdapter reply = new(downChannel);
        CancellationToken invocation = InvocationCancellation(context);
        await using InboundRequest? inboundSlot = TryEnterInbound(context, Id);
        if (inboundSlot is null)
        {
            using CancellationTokenSource refusal = StartTimeout(TtfbTimeout, invocation);
            await ReqRespFraming.WriteErrorChunkAsync(reply, ReqRespFraming.ResponseCode.RateLimited, "Too many concurrent requests", refusal.Token);
            return;
        }

        using BoundedTimeout timeout = StartBoundedTimeout(RespTimeout, MaxSidecarsResponseDuration, invocation);
        CancellationTokenSource cts = timeout.Cts;
        int emitted = 0;
        try
        {
            byte[] requestSsz = await inboundSlot.ReadRequestAsync(reply, MaxRequestLength, cts.Token);
            DataColumnSidecarsByRangeRequest request;
            try
            {
                DataColumnSidecarsByRangeRequest.Decode(requestSsz, out request);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new Eth2ReqRespException($"Malformed data-column-sidecars-by-range request: {e.Message}");
            }

            if (request.Count == 0 || request.Columns is not { Length: > 0 } columns || columns.Length > Eip7594DasConstants.NumberOfColumns)
            {
                throw new Eth2ReqRespException($"Request must have a positive count and 1..{Eip7594DasConstants.NumberOfColumns} columns");
            }

            await ChargeRequestAsync(context, Math.Min(request.Count, MaxRequestDataColumnSidecars / (ulong)columns.Length) * (ulong)columns.Length, MaxRequestDataColumnSidecars, cts);

            // fulu/p2p-interface.md: sidecars MUST be sent in (slot, column_index) order.
            ulong[] orderedColumns = [.. new SortedSet<ulong>(columns)];
            ulong count = request.Count;
            if (clock is not null)
            {
                ulong currentSlot = clock.CurrentSlot;
                count = request.StartSlot > currentSlot ? 0
                    : currentSlot - request.StartSlot == ulong.MaxValue ? count
                    : Math.Min(count, currentSlot - request.StartSlot + 1);
            }

            if (count > 0 && clock is not null && StartsBelowCompleteColumns(request.StartSlot, count, clock))
            {
                throw new Eth2ReqRespException("Requested range reaches below the earliest slot whose columns are all held", ReqRespFraming.ResponseCode.ResourceUnavailable);
            }

            List<(ulong Slot, Hash256 Root)> sinceServed = [];
            // fulu/p2p-interface.md DataColumnSidecarsByRange: bound the walk and refuse an empty reply when slots remain unread.
            ulong walked = Math.Min(count, MaxRequestDataColumnSidecars / (ulong)orderedColumns.Length);
            for (ulong offset = 0; offset < walked && offset <= ulong.MaxValue - request.StartSlot; offset++)
            {
                cts.Token.ThrowIfCancellationRequested();
                ulong slot = request.StartSlot + offset;
                if (!store.TryGetCanonicalRoot(slot, out Hash256? root))
                {
                    continue;
                }

                List<(DataColumnSidecar? Fulu, DataColumnSidecarGloas? Gloas)> held = [];
                foreach (ulong column in orderedColumns)
                {
                    bool read = TryRead(root, column, out DataColumnSidecar? fulu, out DataColumnSidecarGloas? gloas);
                    if (!read && slot >= pool.EarliestCompletelyServableSlot && StoreHoldsUnreadable(root, column))
                    {
                        // Recheck concurrent arrivals before ending the reply (fulu/p2p-interface.md, DataColumnSidecarsByRange).
                        read = TryRead(root, column, out fulu, out gloas);
                        if (!read)
                        {
                            throw new Eth2ReqRespException($"Data column sidecar at slot {slot} index {column} could not be read", ReqRespFraming.ResponseCode.ServerError);
                        }
                    }

                    if (read) held.Add((fulu, gloas));
                }

                if (held.Count == 0)
                {
                    if (emitted == 0) continue;
                    // DataColumnSidecarsByRange: clients MAY limit the reply, which bounds the view kept below.
                    if (sinceServed.Count > (int)BlocksProtocolBase.MaxRequestBlocks) break;
                    sinceServed.Add((slot, root));
                    continue;
                }

                // DataColumnSidecarsByRange: a reply stays on one chain and MAY stop once the view changes after the first sidecar.
                sinceServed.Add((slot, root));
                if (held.Count > (int)MaxRequestDataColumnSidecars - emitted || (emitted > 0 && ViewChanged(sinceServed)))
                {
                    break;
                }

                foreach ((DataColumnSidecar? fulu, DataColumnSidecarGloas? gloas) in held)
                {
                    if (fulu is not null) await WriteSidecarChunkAsync(reply, fulu, cts);
                    else await WriteGloasSidecarChunkAsync(reply, gloas!, cts);
                    emitted++;
                }

                sinceServed.Clear();
                sinceServed.Add((slot, root));
            }

            // DataColumnSidecarsByRange: an empty reply would claim the slots past the walk hold no columns; ResourceUnavailable does not.
            if (emitted == 0 && walked < count)
            {
                throw new Eth2ReqRespException($"No held sidecar in the first {walked} requested slots", ReqRespFraming.ResponseCode.ResourceUnavailable);
            }
        }
        catch (Eth2ReqRespException e)
        {
            RecordRefusal(Id, e.ResponseCode);
            await ReqRespFraming.WriteErrorChunkAsync(reply, e.ResponseCode, e.Message, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (invocation.IsCancellationRequested) return;
            RecordFailure(Id, ReqRespFailureReason.Timeout);
            if (emitted == 0)
            {
                using CancellationTokenSource errorTimeout = StartTimeout(TtfbTimeout, invocation);
                await ReqRespFraming.WriteErrorChunkAsync(reply, ReqRespFraming.ResponseCode.ResourceUnavailable,
                    "Requested column walk exceeded its deadline", errorTimeout.Token);
            }
        }
    }

    private bool TryRead(Hash256 root, ulong column, out DataColumnSidecar? fulu, out DataColumnSidecarGloas? gloas)
    {
        gloas = null;
        return pool.TryGet(root, column, out fulu) || pool.TryGetGloas(root, column, out gloas);
    }

    // Failed reads must not omit held columns (fulu/p2p-interface.md, DataColumnSidecarsByRange).
    private bool StoreHoldsUnreadable(Hash256 root, ulong column)
    {
        try
        {
            return store.HasDataColumnRecord(root, column);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            return true;
        }
    }

    private bool ViewChanged(List<(ulong Slot, Hash256 Root)> sinceServed)
    {
        int index = 0;
        for (ulong offset = 0; offset <= sinceServed[^1].Slot - sinceServed[0].Slot; offset++)
        {
            ulong slot = sinceServed[0].Slot + offset;
            Hash256? expected = index < sinceServed.Count && sinceServed[index].Slot == slot ? sinceServed[index++].Root : null;
            if ((store.TryGetCanonicalRoot(slot, out Hash256? current) ? current : null) != expected) return true;
        }

        return false;
    }

    // Below data_column_serve_range the columns MAY be served as held, so only the part inside it is checked.
    private bool StartsBelowCompleteColumns(ulong startSlot, ulong count, SlotClock slotClock)
    {
        ulong lastSlot = count - 1 > ulong.MaxValue - startSlot ? ulong.MaxValue : startSlot + count - 1;
        ulong serveFrom = Math.Max(startSlot, DataAvailabilityBoundary.ComputeStartSlot(slotClock.CurrentEpoch, Spec));
        ulong serveTo = Math.Min(lastSlot, slotClock.CurrentSlot);
        return serveFrom <= serveTo && serveFrom < pool.EarliestCompletelyServableSlot;
    }
}

/// <summary>A by-range column request that failed after delivering some sidecars; carries them so the caller keeps what arrived.</summary>
/// <remarks>The message is the cause's, unwrapped only from an aggregate, so failure classification by text is unchanged.</remarks>
internal sealed class PartialSidecarsException(Exception cause, IReadOnlyList<DataColumnSidecar> received)
    : Exception(((cause as AggregateException)?.Flatten().InnerException ?? cause).Message, cause)
{
    /// <summary>The sidecars read before the failure: structurally valid and inside the requested window, not yet verified against their blocks.</summary>
    public IReadOnlyList<DataColumnSidecar> Received { get; } = received;
}
