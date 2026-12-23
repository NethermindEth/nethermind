// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Consensus.Tracing;
using Nethermind.State;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.JsonRpc.Modules.DebugModule;

public interface IDebugBridge
{
    /// <inheritdoc cref="IGethStyleTracer.OpenCallBatch"/>
    IGethTraceCallBatch? OpenCallBatch(BlockHeader header, GethTraceOptions options) => null;

    GethLikeTxTrace? GetTransactionTrace(Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);

    /// <summary>Traces a transaction whose canonical block the caller has already found, without looking it up again.</summary>
    /// <remarks>The default looks the block up again, so out-of-tree implementations keep compiling.</remarks>
    GethLikeTxTrace? GetTransactionTrace(Hash256 blockHash, Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        GetTransactionTrace(transactionHash, cancellationToken, gethTraceOptions, writer, pipeWriter);

    /// <remarks>Retained for out-of-tree plugins; nothing in the repository calls it.</remarks>
    [Obsolete("Use the Hash256 overload: a block number resolves only the canonical block at that height.")]
    GethLikeTxTrace? GetTransactionTrace(ulong blockNumber, int index, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? GetTransactionTrace(Hash256 blockHash, int index, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? GetTransactionTrace(byte[] blockRlp, Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? GetTransactionTrace(Block block, Hash256 txHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    GethLikeTxTrace? GetTransactionTrace(Transaction transaction, BlockParameter blockParameter, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(BlockParameter blockParameter, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(byte[] blockRlp, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(Block block, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null);
    IReadOnlyCollection<Hash256> GetBlockIntermediateRoots(Hash256 blockHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null);
    StorageRangeVisitor GetStorageRange(Block block, int txIndex, Address address, in ValueHash256 startKey, int limit, CancellationToken cancellationToken);
    Block? GetBlock(BlockParameter param);
    byte[]? GetBlockRlp(BlockParameter param);
    byte[]? GetDbValue(string dbName, byte[] key);
    object? GetConfigValue(string category, string name);
    ChainLevelInfo? GetLevelInfo(ulong number);
    /// <summary>Deletes chain levels from the given block number onward.</summary>
    /// <remarks>
    /// Requires paused, drained block processing and preserves historical sync progress, including when forced.
    /// Requires no active initial synchronization. Deletion at or below the sync pivot also requires completed historical sync.
    /// Replacement heads require a canonical body and state available for processing. A deleted pivot moves to the
    /// surviving head after successful deletion, provided all retained historical progress is at or below that head.
    /// </remarks>
    /// <returns>The number of deleted levels, an invalid-params error for an invalid range, or a resource-unavailable error when maintenance is unsafe.</returns>
    ResultWrapper<int> DeleteChainSlice(ulong startNumber, bool force = false);
    /// <inheritdoc cref="UpdateHeadBlock(BlockParameter)"/>
    bool UpdateHeadBlock(Hash256 blockHash);
    /// <summary>Rewinds to a canonical block with state available for block processing and prunes abandoned flat-state snapshots.</summary>
    /// <remarks>
    /// Does not requeue removed transactions or clear receipt indexes, safe/finalized hashes or historical download progress.
    /// Availability checks enforce retention, not a full scan for missing trie descendants.
    /// Receipt lookups may still return removed transactions. Requires paused, drained block processing and quiescent persistence.
    /// Refuses active initial synchronization. A pivot above the target must move with it: the rewind is refused unless historical
    /// downloads are complete and every retained progress marker is at or below the target. Backfill permits rewinds at or above the pivot.
    /// Concurrent synchronization may receive retryable canonical-update refusals during maintenance.
    /// Returns false on mutation contention or overlap with another debug head reset or chain-slice deletion.
    /// Same-payload replay remains unsupported because processed markers and cached VALID results are retained;
    /// use fresh replacement payloads.
    /// </remarks>
    /// <returns>Whether the rewind succeeded.</returns>
    bool UpdateHeadBlock(BlockParameter blockParameter);
    Task<bool> MigrateReceipts(ulong from, ulong to);
    void InsertReceipts(BlockParameter blockParameter, TxReceipt[] receipts);
    SyncReportSummary GetCurrentSyncStage();
    bool HaveNotSyncedHeadersYet();
    IEnumerable<string> TraceBlockToFile(Hash256 blockHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null);
    IEnumerable<string> TraceBadBlockToFile(Hash256 blockHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null);
    public IEnumerable<Block> GetBadBlocks();
    TxReceipt[] GetReceiptsForBlock(Block block);
    /// <summary>Returns the mined transaction with the given hash or, failing that, the pending one from the transaction pool.</summary>
    /// <returns>The transaction, or <see langword="default"/> when neither has it.</returns>
    MempoolTransaction? GetTransactionFromHash(Hash256 hash);
    Hash256? GetTransactionBlockHash(Hash256 transactionHash);
    IEnumerable<IEnumerable<GethLikeTxTrace>> GetBundleTraces(TransactionBundle[] bundles, BlockParameter blockParameter, ulong? gasCap, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null);
}
