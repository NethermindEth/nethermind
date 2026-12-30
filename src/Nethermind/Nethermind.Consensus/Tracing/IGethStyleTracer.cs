// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.State;

namespace Nethermind.Consensus.Tracing;

/// <summary>Traces independent calls against the same block and trace options.</summary>
public interface IGethTraceCallBatch : IDisposable
{
    GethLikeTxTrace? Trace(Transaction tx, CancellationToken token, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
}

/// <summary>A call batch that can also charge a buffered call's trace data to budgets of its own.</summary>
/// <remarks>Callers trace each call on its own, with its own budgets, through a batch that does not implement this.</remarks>
internal interface IBudgetedGethTraceCallBatch : IGethTraceCallBatch
{
    /// <summary>Traces a buffered call that charges its trace data to its own budgets.</summary>
    /// <param name="nativeTraceDataBudget">Replaces the native tracer data budget of the batch options when not null.</param>
    /// <param name="javaScriptResultBudget">Replaces the JavaScript result budget of the batch options when not null.</param>
    /// <remarks>Per-call budgets, usually children of the shared ones, let the caller give back what the call charged.</remarks>
    GethLikeTxTrace? Trace(Transaction tx, TraceDataBudget? nativeTraceDataBudget, TraceDataBudget? javaScriptResultBudget, CancellationToken token);
}

public interface IGethStyleTracer
{
    /// <summary>Opens a reusable call scope, or returns null to trace each call independently.</summary>
    IGethTraceCallBatch? OpenCallBatch(BlockHeader header, GethTraceOptions options) => null;

    /// <summary>
    /// Trace a single transaction. When <paramref name="writer"/> is non-null and the selected
    /// tracer supports streaming, struct-log entries are serialised into the writer as they are
    /// produced (returned value contains only the header fields).
    /// </summary>
    GethLikeTxTrace? Trace(Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);

    /// <summary>Traces a transaction whose canonical block the caller has already found, without looking it up again.</summary>
    /// <remarks>The default looks the block up again, so out-of-tree implementations keep compiling.</remarks>
    GethLikeTxTrace? Trace(Hash256 blockHash, Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        Trace(txHash, options, cancellationToken, writer, pipeWriter);
    GethLikeTxTrace? Trace(ulong blockNumber, Transaction transaction, GethTraceOptions options, CancellationToken cancellationToken);

    /// <remarks>Retained for out-of-tree plugins; in-tree only the matching deprecated debug-bridge overload forwards to it.</remarks>
    [Obsolete("Use the Hash256 overload: a block number resolves only the canonical block at that height.")]
    GethLikeTxTrace? Trace(ulong blockNumber, int txIndex, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? Trace(Hash256 blockHash, int txIndex, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? Trace(byte[] blockRlp, Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? Trace(Block block, Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? Trace(BlockParameter blockParameter, Transaction tx, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);

    /// <summary>
    /// Trace all transactions in a block. When <paramref name="writer"/> is non-null, each per-tx
    /// envelope is written directly into the writer as the block executes and the return value is
    /// an empty collection (nothing is buffered).
    /// </summary>
    IReadOnlyCollection<GethLikeTxTrace> TraceBlock(BlockParameter blockParameter, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<GethLikeTxTrace> TraceBlock(byte[] blockRlp, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<GethLikeTxTrace> TraceBlock(Block block, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    /// <summary>
    /// Replays <paramref name="blockHash"/> and returns the world-state root after each transaction
    /// in execution order. EIP-4788/EIP-2935 system calls and withdrawals do not produce an entry.
    /// </summary>
    /// <param name="blockHash">Hash of a canonical or bad-stored block to replay.</param>
    /// <param name="options">Trace options (state overrides are applied to the parent base state).</param>
    /// <param name="cancellationToken">Cooperative cancellation.</param>
    /// <returns>Post-tx state roots in execution order; failed transactions still produce a root.</returns>
    IReadOnlyCollection<Hash256> TraceBlockIntermediateRoots(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken);
    /// <summary>
    /// Collects storage slots of <paramref name="address"/> as they are before transaction <paramref name="txIndex"/>
    /// of <paramref name="block"/> runs, replaying the preceding transactions on the parent state.
    /// </summary>
    /// <param name="startKey">The hashed slot key to start at.</param>
    /// <param name="limit">The maximum number of slots to collect.</param>
    /// <exception cref="System.NotSupportedException">The chain's block processor cannot stop the replay before a transaction.</exception>
    StorageRangeVisitor StorageRangeAt(Block block, int txIndex, Address address, in ValueHash256 startKey, int limit, CancellationToken cancellationToken);
    IEnumerable<string> TraceBlockToFile(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken);
    IEnumerable<string> TraceBadBlockToFile(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken);
}
