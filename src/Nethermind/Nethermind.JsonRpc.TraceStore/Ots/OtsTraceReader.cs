// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.JsonRpc.TraceStore.Ots;

internal static class OtsTraceReader
{
    internal static SearchResult<List<ParityLikeTxTrace>> Read(IDb store, ITraceSerializer<ParityLikeTxTrace> serializer,
        ITraceStoreConfig config, BlockHeader header) => Read(store, serializer, config, header, out _);

    private static SearchResult<List<ParityLikeTxTrace>> Read(IDb store, ITraceSerializer<ParityLikeTxTrace> serializer,
        ITraceStoreConfig config, BlockHeader header, out bool missing)
    {
        missing = false;
        if ((config.TraceTypes & ParityTraceTypes.Trace) == 0)
            return new("OTS requires TraceStore.TraceTypes to include Trace.", ErrorCodes.ResourceUnavailable);

        Span<byte> data = store.GetSpan(header.Hash!);
        try
        {
            missing = data.IsEmpty;
            if (!missing && serializer.Deserialize(data) is { } traces) return new(traces);
            return new($"Stored traces for block {header.Number} ({header.Hash}) are unavailable; OTS cannot certify complete history.", ErrorCodes.ResourceUnavailable);
        }
        finally { store.DangerousReleaseMemory(data); }
    }

    internal static SearchResult<ParityLikeTxTrace> ReadTransaction(IDb store, ITraceSerializer<ParityLikeTxTrace> serializer,
        ITraceStoreConfig config, Block block, Hash256 hash, CancellationToken ct,
        Func<Block, Hash256, CancellationToken, SearchResult<ParityLikeTxTrace>>? replay)
    {
        ct.ThrowIfCancellationRequested();
        SearchResult<List<ParityLikeTxTrace>> stored = Read(store, serializer, config, block.Header, out bool missing);
        if (replay is not null && missing && !store.KeyExists(block.Hash!))
        {
            // A stale receipt can name a canonical replacement block that does not contain this transaction.
            foreach (Transaction transaction in block.Transactions)
            {
                ct.ThrowIfCancellationRequested();
                if (transaction.Hash == hash) return replay(block, hash, ct);
            }
        }
        if (stored.IsError) return new(stored.Error!, stored.ErrorCode);

        foreach (ParityLikeTxTrace trace in stored.Object!)
        {
            ct.ThrowIfCancellationRequested();
            if (trace.TransactionHash == hash) return new(trace);
        }

        return new($"Stored trace for {hash} is unavailable.", ErrorCodes.ResourceUnavailable);
    }

    internal static string? Validate(Block block, List<ParityLikeTxTrace> traces, CancellationToken ct) =>
        Validate(block, traces, ct, out _);

    internal static string? Validate(Block block, List<ParityLikeTxTrace> traces, CancellationToken ct, out bool[] validatedPositions)
    {
        bool[] seen = new bool[block.Transactions.Length];
        validatedPositions = seen;
        foreach (ParityLikeTxTrace trace in traces)
        {
            ct.ThrowIfCancellationRequested();
            if (trace.TransactionHash is null) continue; // Block rewards are not transactions.
            if (trace.TransactionPosition is not { } position || (uint)position >= (uint)seen.Length
                || seen[position] || trace.TransactionHash != block.Transactions[position].Hash || trace.Action is null
                || trace.BlockHash != block.Hash || trace.BlockNumber != block.Number)
                return $"Incomplete or inconsistent transaction traces for block {block.Number}.";
            seen[position] = true;
        }
        return Array.IndexOf(seen, false) >= 0 ? $"Incomplete transaction traces for block {block.Number}." : null;
    }
}
