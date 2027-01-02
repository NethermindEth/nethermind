// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>Thrown when reading or replaying a block exceeds a server-imposed trace data budget.</summary>
public sealed class QueryBudgetExceededException(ulong blockNumber, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public ulong BlockNumber { get; } = blockNumber;
}

/// <summary>Frame filter and field selection forwarded to <see cref="IStoredTraceSource.ReadFrames"/>.</summary>
public sealed record QueryTraceFilter(
    HashSet<Address>? From,
    HashSet<Address>? To,
    byte[][]? Selectors,
    bool IncludeReverted,
    bool TransfersOnly,
    HashSet<string>? SelectedFields,
    long MaxResponseBytes = QueryRpcModule.DefaultMaxResponseBytes);

/// <summary>Stored Parity-style traces of canonical blocks, read by <see cref="IQueryRpcModule.eth_queryTraces"/>.</summary>
public interface IStoredTraceSource
{
    /// <summary>
    /// Returns, in traversal order, the canonical blocks from <paramref name="low"/> to <paramref name="high"/> that may hold
    /// call frames of <paramref name="addresses"/>, or every block when <paramref name="addresses"/> is empty, with their
    /// stored transaction traces.
    /// </summary>
    /// <remarks>The selection may include blocks without such frames; callers match every frame.</remarks>
    /// <exception cref="Nethermind.Blockchain.Find.ResourceNotFoundException">The traces of a block are not stored.</exception>
    IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken);

    /// <summary>
    /// Returns, in traversal order, the canonical blocks from <paramref name="low"/> to <paramref name="high"/> with only
    /// the call frames matching <paramref name="filter"/>. Implementations may scan stored bytes directly without materializing
    /// full trace trees.
    /// </summary>
    IEnumerable<(BlockHeader Header, List<QueryFrame> Frames)> ReadFrames(ulong low, ulong high, bool descending, QueryTraceFilter filter, CancellationToken cancellationToken) =>
        QueryFrame.ReadFromTraces(this, low, high, descending, filter, cancellationToken);

    /// <summary>
    /// Verifies that stored traces are still available across <paramref name="low"/>..<paramref name="high"/>,
    /// throwing <see cref="Nethermind.Blockchain.Find.ResourceNotFoundException"/> if any required traces were pruned.
    /// </summary>
    void EnsureRangeAvailable(ulong low, ulong high, CancellationToken cancellationToken)
    {
        if (low > high) return;
        cancellationToken.ThrowIfCancellationRequested();
        foreach ((BlockHeader, IReadOnlyList<ParityLikeTxTrace>) _ in Read(low, high, descending: false, [], cancellationToken))
            cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Verifies that stored transaction root traces are available across <paramref name="low"/>..<paramref name="high"/>
    /// without requiring child precompile capture or historical replay.
    /// </summary>
    void EnsureRootOutcomesAvailable(ulong low, ulong high, CancellationToken cancellationToken) =>
        EnsureRangeAvailable(low, high, cancellationToken);

    /// <summary>
    /// Reads authoritative transaction statuses (<c>1</c> for success, <c>0</c> for failure) from the stored root
    /// traces of <paramref name="block"/> without requiring child precompile capture or historical replay.
    /// </summary>
    Dictionary<int, long> ReadRootStatuses(Block block, CancellationToken cancellationToken)
    {
        Dictionary<int, long> statuses = [];
        foreach ((BlockHeader header, IReadOnlyList<ParityLikeTxTrace> traces) in Read(block.Number, block.Number, descending: false, [], cancellationToken))
        {
            if (header.Hash != block.Hash) continue;
            foreach (ParityLikeTxTrace trace in traces)
            {
                if (trace.TransactionPosition is { } pos && trace.Action is { } root)
                    statuses[pos] = root.Error is null ? 1L : 0L;
            }
        }

        return statuses;
    }
}

/// <summary>Replays canonical blocks in a private execution scope to materialize complete query traces.</summary>
public interface IQueryTraceReplayer
{
    /// <summary>Returns whether full parent state is available to replay <paramref name="header"/>.</summary>
    bool CanReplayForQuery(BlockHeader header);

    /// <summary>Replays <paramref name="block"/> with precompile capture enabled.</summary>
    List<ParityLikeTxTrace>? ReplayForQuery(Block block, CancellationToken cancellationToken);
}

/// <summary>Creates an isolated <see cref="IQueryTraceReplayer"/> owning a private execution scope.</summary>
public interface IQueryTraceReplayerFactory
{
    IQueryTraceReplayer Create();
}
