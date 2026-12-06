// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using Nethermind.Core;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class NativeMainProcessingHistory(NativeCanonicalHistory history, EezChainRules rules)
{
    private readonly NativeHistorySchedule _schedule = new(rules.Schedule!.GenesisTimestamp, rules.Schedule.BlockIntervalSeconds,
        rules.Schedule.SyncIntervalBlocks, rules.NativeHistoryOffset);

    internal NativeL1HeaderChain Read(Block block, in NativeHistoryState prior, CancellationToken token)
    {
        NativeHistoryEnvelope? envelope = block.Transactions is [NativeHistoryTransaction import, ..] ? import.Envelope : null;
        ulong last = _schedule.LastBlockRead(block.Timestamp, in prior, envelope, rules.Schedule!);
        return history.TryRead() is { } ready && Holds(ready, in prior, envelope, last)
            ? ready
            : history.PrepareCanonical(prior.Endpoint, last, token).GetAwaiter().GetResult();
    }

    private static bool Holds(NativeL1HeaderChain ready, in NativeHistoryState prior, NativeHistoryEnvelope? envelope, ulong last)
    {
        if (ready.FirstNumber > prior.Endpoint || ready.Endpoint.Number < last || ready.At(prior.Endpoint).Hash != prior.EndpointHash)
            return false;
        if (envelope is null) return true;
        foreach (NativeHistoryBlock imported in envelope.Blocks)
        {
            if (ready.At(imported.Number).Hash != imported.Hash) return false;
        }
        return true;
    }
}
