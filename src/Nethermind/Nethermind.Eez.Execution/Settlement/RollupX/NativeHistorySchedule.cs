// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>The delayed L1 history cutoff selected at each aligned L2 timestamp.</summary>
internal sealed class NativeHistorySchedule
{
    internal ulong FirstCutoff { get; }
    internal ulong BlockInterval { get; }
    internal ulong Interval { get; }
    internal ulong Delay { get; }
    internal ulong BootstrapCutoff => FirstCutoff - Interval;

    internal NativeHistorySchedule(ulong firstCutoff, ulong blockInterval, uint positions, uint offset)
    {
        if (blockInterval == 0 || positions < 2 || offset >= positions || blockInterval > ulong.MaxValue / positions)
            throw new ArgumentException("Invalid history update schedule.");
        ulong interval = blockInterval * positions;
        ulong delay = blockInterval * ((ulong)offset + 1);
        if (firstCutoff < interval || firstCutoff > ulong.MaxValue - delay)
            throw new ArgumentException("History bootstrap or first update exceeds the timestamp range.");
        FirstCutoff = firstCutoff;
        BlockInterval = blockInterval;
        Interval = interval;
        Delay = delay;
    }

    internal ulong SourceCutoff(ulong timestamp)
    {
        if (timestamp < FirstCutoff || (timestamp - FirstCutoff) % BlockInterval != 0)
            throw new ArgumentException("L2 timestamp is outside the history schedule.");
        ulong elapsed = timestamp - FirstCutoff;
        return elapsed < Delay ? BootstrapCutoff : FirstCutoff + ((elapsed - Delay) / Interval) * Interval;
    }

    internal NativeHistoryExecution VerifyBlocks(ulong timestamp, in NativeHistoryState state, NativeL1HeaderChain chain, NativeHistoryEnvelope? envelope)
    {
        if (timestamp <= FirstCutoff || (timestamp - FirstCutoff) % BlockInterval != 0)
            throw NativeL1Header.Invalid("history requires an aligned post-genesis timestamp");
        ulong cutoff = SourceCutoff(timestamp);
        if (chain.At(state.Endpoint).Hash != state.EndpointHash)
            throw NativeL1Header.Invalid("parent history state mismatch");
        if (timestamp - cutoff != Delay && envelope is not null)
            throw NativeL1Header.Invalid("off-schedule history transaction");
        NativeL1Header source = chain.At(state.Endpoint);
        if (envelope is not null)
        {
            ulong previous = state.Imported ? state.Endpoint : 0;
            foreach (NativeHistoryBlock block in envelope.Blocks)
            {
                if (block.Number <= previous || block.Number < state.Endpoint)
                    throw NativeL1Header.Invalid("history block numbers do not increase");
                source = chain.At(block.Number);
                if (source.Hash != block.Hash)
                    throw NativeL1Header.Invalid("history transaction differs from authenticated headers");
                previous = block.Number;
            }
        }
        if (source.Timestamp > cutoff) throw NativeL1Header.Invalid("origin is newer than delayed cutoff");
        return new NativeHistoryExecution(cutoff, source.Number, source.Hash, source.PrevRandao, state.Imported || envelope is not null);
    }
}

/// <summary>History values read from the authenticated parent state, rather than an RPC assertion.</summary>
internal readonly record struct NativeHistoryState(ulong FirstNumber, ulong Endpoint, ValueHash256 EndpointHash, ulong ScheduleCutoff, bool Imported = true);

/// <summary>Recorded origin; final anchor authorization remains required.</summary>
internal readonly record struct NativeHistoryExecution(ulong Cutoff, ulong OriginNumber, ValueHash256 OriginHash,
    ValueHash256 PrevRandao, bool Imported = false);
