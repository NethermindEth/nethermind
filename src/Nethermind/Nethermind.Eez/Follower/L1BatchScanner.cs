// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Posting;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;

namespace Nethermind.Eez.Follower;

/// <summary>A batch mined on L1 and what L1 settled of it.</summary>
public readonly record struct ScannedBatch(L1Batch Batch, L1Settlement Settlement);

/// <summary>An L1 block that settled our rollup: its batch logs, in transaction order, and the roots it emitted for us.</summary>
public sealed record L1SettlingBlock(ulong Number, Hash256 Hash, EezL1Log[] BatchLogs, SettledRoot[] Roots);

/// <summary>Finds what L1 settled for our rollup.</summary>
public interface IL1BatchScanner
{
    /// <returns>The blocks from <paramref name="fromBlock"/> to <paramref name="toBlock"/> that settled our rollup, in L1 order.</returns>
    /// <exception cref="L1SourceIncompleteException">The reads disagree or the node cannot serve them yet; retry the range.</exception>
    Task<L1SettlingBlock[]> FindSettlingBlocks(ulong fromBlock, ulong toBlock, CancellationToken token);

    /// <param name="header">The header of <paramref name="block"/>.</param>
    /// <returns>The batches of <paramref name="block"/> and what L1 settled of each, in L1 order.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 reorganized the block or cannot serve its transactions yet.</exception>
    Task<ScannedBatch[]> Scan(L1SettlingBlock block, EezL1Block header, CancellationToken token);
}

/// <summary>A committed <c>postAndVerifyBatch</c> call to the registry, with the blobs of the transaction it ran in.</summary>
public readonly record struct L1PostCall(byte[] Input, Hash256[] BlobHashes);

/// <summary>
/// Finds batches by the registry's <c>BatchPosted</c> logs and settlements by our rollup's <c>L2ExecutionPerformed</c>
/// logs; receipts are never read. Logs are read for a whole range, but a batch's calldata only for a block that settled
/// our rollup, one block at a time, and only for the transactions whose <c>BatchPosted</c> lists our rollup. A direct
/// post is its own call; any other such transaction makes the scan trace the block once and read the calls it made.
/// </summary>
public sealed class L1BatchScanner(IEezL1Api l1, IEezL1TraceApi trace, Address registry, ulong rollupId, ILogManager logManager) : IL1BatchScanner
{
    public static readonly Hash256 BatchPostedTopic = Keccak.Compute("BatchPosted(bytes32,uint64[])");
    public static readonly Hash256 L2ExecutionPerformedTopic = Keccak.Compute("L2ExecutionPerformed(uint64,bytes32,uint256)");

    private readonly ILogger _logger = logManager.GetClassLogger<L1BatchScanner>();

    /// <summary>
    /// The root an <c>L2ExecutionPerformed</c> log settles: the first of its two data words, the second being the
    /// rollup's ether balance.
    /// </summary>
    /// <returns><see langword="null"/> when the log is not shaped like one.</returns>
    public static ValueHash256? SettledRootOf(EezL1Log log) =>
        log.Data is { Length: 2 * Hash256.Size } data ? new ValueHash256(data.AsSpan(0, Hash256.Size)) : default(ValueHash256?);

    /// <summary>The indexed <c>rollupId</c> topic of our rollup's <c>L2ExecutionPerformed</c> logs.</summary>
    public static Hash256 RollupTopic(ulong rollupId) => new(new UInt256(rollupId).ToBigEndian());

    public Task<L1SettlingBlock[]> FindSettlingBlocks(ulong fromBlock, ulong toBlock, CancellationToken token) =>
        FindSettlingBlocks(l1, registry, rollupId, fromBlock, toBlock, token);

    /// <inheritdoc cref="IL1BatchScanner.FindSettlingBlocks"/>
    public static async Task<L1SettlingBlock[]> FindSettlingBlocks(IEezL1Api l1, Address registry, ulong rollupId, ulong fromBlock, ulong toBlock, CancellationToken token)
    {
        List<EezL1Log> rootLogs = await l1.GetAllLogs(registry, L2ExecutionPerformedTopic, RollupTopic(rollupId), fromBlock, toBlock, token);
        if (rootLogs.Count == 0)
        {
            return [];
        }

        List<EezL1Log> batchLogs = await l1.GetAllLogs(registry, BatchPostedTopic, null, fromBlock, toBlock, token);
        rootLogs.Sort(Compare);
        batchLogs.Sort(Compare);

        List<L1SettlingBlock> blocks = [];
        int batch = 0;
        int root = 0;
        while (root < rootLogs.Count)
        {
            EezL1Log first = rootLogs[root];
            List<SettledRoot> roots = [];
            for (; root < rootLogs.Count && rootLogs[root].BlockNumber == first.BlockNumber; root++)
            {
                EezL1Log log = rootLogs[root];
                EnsureOnFork(log, first.BlockHash);
                if (SettledRootOf(log) is { } settled)
                {
                    roots.Add(new SettledRoot(log.BlockNumber, log.BlockHash, log.TransactionIndex, log.LogIndex, settled));
                }
            }

            while (batch < batchLogs.Count && batchLogs[batch].BlockNumber < first.BlockNumber)
            {
                batch++;
            }

            int blockStart = batch;
            for (; batch < batchLogs.Count && batchLogs[batch].BlockNumber == first.BlockNumber; batch++)
            {
                EnsureOnFork(batchLogs[batch], first.BlockHash);
            }

            blocks.Add(new L1SettlingBlock(first.BlockNumber, first.BlockHash, CollectionsMarshal.AsSpan(batchLogs)[blockStart..batch].ToArray(), [.. roots]));
        }

        return [.. blocks];
    }

    public async Task<ScannedBatch[]> Scan(L1SettlingBlock block, EezL1Block header, CancellationToken token)
    {
        EezL1Log[] logs = block.BatchLogs;
        ulong[][] posted = new ulong[logs.Length][];
        List<PostingTransaction> transactions = [];
        List<int> traced = [];
        for (int first = 0, end; first < logs.Length; first = end)
        {
            bool listsUs = false;
            for (end = first; end < logs.Length && logs[end].TransactionIndex == logs[first].TransactionIndex; end++)
            {
                posted[end] = PostedRollupIds(logs[end], validate: true);
                listsUs |= Array.IndexOf(posted[end], rollupId) >= 0;
            }

            if (!listsUs)
            {
                continue;
            }

            EezL1Transaction transaction = await Transaction(logs[first], token);
            Hash256[] blobHashes = transaction.BlobVersionedHashes ?? [];
            if (IsPost(transaction.To, transaction.Input, registry))
            {
                transactions.Add(new PostingTransaction(first, end, blobHashes, [new L1PostCall(transaction.Input, blobHashes)], end - first));
            }
            else
            {
                traced.Add(transactions.Count);
                transactions.Add(new PostingTransaction(first, end, blobHashes, null, 0));
            }
        }

        if (traced.Count > 0)
        {
            if (_logger.IsInfo) _logger.Info($"tracing a block whose contract post lists our rollup: L1 block {block.Number} ({block.Hash}), {traced.Count} transactions.");
            EezL1CallFrame[] frames = await Trace(block, traced, transactions, token);
            for (int i = 0; i < traced.Count; i++)
            {
                PostingTransaction transaction = transactions[traced[i]];
                EezL1Log log = logs[transaction.First];
                L1PostCall[] calls = CallsInTransaction(frames[i], registry, transaction.BlobHashes, out int committed)
                    ?? throw new EezFollowerException($"L1 block {log.BlockNumber} transaction {log.TransactionHash}: the trace nests a committed post.");
                transactions[traced[i]] = transaction with { Calls = calls, Committed = committed };
            }
        }

        List<L1Batch> batches = [with(logs.Length)];
        foreach (PostingTransaction transaction in transactions)
        {
            EnsureCallCount(transaction, logs[transaction.First]);
            for (int i = transaction.First; i < transaction.End; i++)
            {
                if (Array.IndexOf(posted[i], rollupId) >= 0)
                {
                    batches.Add(Batch(transaction.Calls![i - transaction.First], posted[i], logs[i]));
                }
            }
        }

        L1Settlement[] settlements = SettlementAttribution.Attribute(batches, block.Roots);
        ScannedBatch[] result = new ScannedBatch[batches.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new ScannedBatch(batches[i], settlements[i]);
        }

        return result;
    }

    /// <summary>
    /// The committed <c>postAndVerifyBatch</c> calls to <paramref name="registry"/> in a traced transaction, in execution
    /// order, each with the blobs of the transaction, since <c>BLOBHASH</c> reads them in every frame. Only a <c>CALL</c>
    /// posts, and nothing under a failed frame commits.
    /// </summary>
    /// <param name="committed">How many <c>BatchPosted</c> logs the committed frames emitted.</param>
    /// <returns><see langword="null"/> when a committed post runs inside another, which the registry reverts.</returns>
    public static L1PostCall[]? CallsInTransaction(in EezL1CallFrame root, Address registry, Hash256[] blobHashes, out int committed)
    {
        List<L1PostCall> calls = [];
        committed = 0;
        return Walk(root, registry, blobHashes, inside: false, calls, ref committed) ? [.. calls] : null;
    }

    private static bool Walk(in EezL1CallFrame frame, Address registry, Hash256[] blobHashes, bool inside, List<L1PostCall> calls, ref int committed)
    {
        if (frame.Error is not null || frame.RevertReason is not null)
        {
            return true;
        }

        bool post = frame.Type == "CALL" && IsPost(frame.To, frame.Input ?? [], registry);
        if (post && inside)
        {
            return false;
        }

        if (post)
        {
            calls.Add(new L1PostCall(frame.Input!, blobHashes));
        }

        foreach (EezL1FrameLog log in frame.Logs ?? [])
        {
            if (log.Address == registry && log.Topics is [{ } topic, ..] && topic == BatchPostedTopic)
            {
                committed++;
            }
        }

        foreach (EezL1CallFrame call in frame.Calls ?? [])
        {
            if (!Walk(call, registry, blobHashes, inside || post, calls, ref committed))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPost(Address? to, byte[] input, Address registry) =>
        to == registry && input.Length >= sizeof(uint) && BinaryPrimitives.ReadUInt32BigEndian(input) == EezCalldata.PostAndVerifyBatchSelector;

    /// <exception cref="L1SourceIncompleteException">L1 reorganized the block or cannot serve the transaction yet.</exception>
    private async Task<EezL1Transaction> Transaction(EezL1Log log, CancellationToken token)
    {
        EezL1Transaction transaction = await l1.GetTransactionByBlockHashAndIndex(log.BlockHash, log.TransactionIndex, token)
            ?? throw new L1SourceIncompleteException(log.BlockNumber, $"L1 block {log.BlockHash} has no transaction {log.TransactionIndex}.");
        return transaction.Hash == log.TransactionHash ? transaction
            : throw new L1SourceIncompleteException(log.BlockNumber, $"Transaction {log.TransactionIndex} of L1 block {log.BlockHash} is not {log.TransactionHash}: L1 reorganized during the scan.");
    }

    /// <summary>Traces <paramref name="block"/> once and returns the call tree of each traced transaction, in order.</summary>
    /// <exception cref="EezFollowerException">The trace endpoint does not serve the debug namespace.</exception>
    /// <exception cref="L1SourceIncompleteException">The trace endpoint lags, or fails to trace a transaction the scan reads.</exception>
    private async Task<EezL1CallFrame[]> Trace(L1SettlingBlock block, List<int> traced, List<PostingTransaction> transactions, CancellationToken token)
    {
        if (await trace.GetBlockByHash(block.Hash, token) is null)
        {
            throw new L1SourceIncompleteException(block.Number, $"The trace endpoint does not serve L1 block {block.Hash} yet.");
        }

        RpcAnswer<EezL1TransactionTrace[]> answer = await trace.TraceBlockByHash(block.Hash, token);
        if (answer.ErrorCode == ErrorCodes.MethodNotFound)
        {
            throw new EezFollowerException($"L1 trace unavailable at block {block.Number}: the trace endpoint has no debug_traceBlockByHash ({answer.ErrorMessage}), " +
                $"and block {block.Hash} holds a batch a contract posted for this rollup; set Eez.{nameof(IEezConfig.L1TraceRpcUrl)} " +
                "to an L1 node that serves the debug namespace and keeps state for this block.");
        }

        if (answer.IsError)
        {
            throw TraceFailed(block, $"debug_traceBlockByHash: {answer.ErrorMessage}");
        }

        EezL1TransactionTrace[] results = answer.Result ?? [];
        EezL1CallFrame[] frames = new EezL1CallFrame[traced.Count];
        for (int i = 0; i < frames.Length; i++)
        {
            Hash256 hash = block.BatchLogs[transactions[traced[i]].First].TransactionHash;
            int found = 0;
            while (found < results.Length && results[found].TxHash != hash)
            {
                found++;
            }

            frames[i] = found == results.Length ? throw TraceFailed(block, $"no result for transaction {hash}")
                : results[found] is { Result: { Type: not null } frame } ? frame
                : results[found].Error is { } error ? throw TraceFailed(block, $"transaction {hash} failed to trace: {error}")
                : throw TraceFailed(block, $"transaction {hash}: the result is not a callTracer frame");
        }

        return frames;
    }

    private L1SourceIncompleteException TraceFailed(L1SettlingBlock block, string detail)
    {
        if (_logger.IsError) _logger.Error($"L1 block trace failed; the trace endpoint may lack state for this block or cap the response (trace timeout, response size) - " +
            $"point Eez.{nameof(IEezConfig.L1TraceRpcUrl)} at an L1 node that has the state and room. L1 block {block.Number} ({block.Hash}): {detail}");
        return new L1SourceIncompleteException(block.Number, $"Trace of L1 block {block.Number} ({block.Hash}): {detail}");
    }

    /// <summary>
    /// The k-th committed call of a transaction made its k-th <c>BatchPosted</c>, so the trace and the logs must agree on
    /// how many posts the transaction committed.
    /// </summary>
    /// <exception cref="EezFollowerException">They disagree, or a <c>BatchPosted</c> has no <c>CALL</c> of its own.</exception>
    private static void EnsureCallCount(in PostingTransaction transaction, in EezL1Log log)
    {
        int made = transaction.Calls!.Length;
        int posted = transaction.End - transaction.First;
        string counts = $"{made} calls, {transaction.Committed} BatchPosted traced; {posted} BatchPosted logged";
        if (transaction.Committed != posted || made > posted)
        {
            throw new EezFollowerException($"Transaction {log.TransactionHash} in L1 block {log.BlockNumber}: {counts}.");
        }

        if (made < posted)
        {
            throw new EezFollowerException($"Unsupported batch post in transaction {log.TransactionHash} of L1 block {log.BlockNumber}, posted without a CALL of its own " +
                $"(by DELEGATECALL or upgradeToAndCall): {counts}.");
        }
    }

    /// <summary>The batch <paramref name="call"/> posted, checked against its own <c>BatchPosted</c>, which lists our rollup.</summary>
    /// <exception cref="EezFollowerException">The call does not decode, or lists other rollups than its log.</exception>
    private L1Batch Batch(in L1PostCall call, ulong[] posted, in EezL1Log log)
    {
        PostBatch decoded;
        try
        {
            decoded = EezCalldata.DecodePostedBatch(call.Input, validate: true);
        }
        catch (EezAbiException e)
        {
            throw new EezFollowerException($"Batch {log.TransactionHash} in L1 block {log.BlockNumber} posts rollup {rollupId} with calldata that does not decode: {e.Message}", e);
        }

        EnsurePostedRollups(decoded, posted, log);
        return L1Batch.Of(decoded, decoded.CallData, rollupId, log.BlockNumber, log.BlockHash, log.TransactionHash, log.TransactionIndex);
    }

    /// <summary>A transaction whose <c>BatchPosted</c> logs, <paramref name="First"/> to <paramref name="End"/> of its block, list our rollup.</summary>
    /// <param name="Calls">Its committed posts, in execution order; <see langword="null"/> until the block is traced.</param>
    /// <param name="Committed">How many <c>BatchPosted</c> logs its committed calls emitted.</param>
    private readonly record struct PostingTransaction(int First, int End, Hash256[] BlobHashes, L1PostCall[]? Calls, int Committed);

    /// <summary>The rollups a <c>BatchPosted</c> log lists.</summary>
    /// <exception cref="EezFollowerException">The log data does not decode.</exception>
    public static ulong[] PostedRollupIds(in EezL1Log log, bool validate)
    {
        try
        {
            return EezCalldata.DecodeBatchPostedRollupIds(log.Data, validate);
        }
        catch (EezAbiException e)
        {
            throw new EezFollowerException($"The BatchPosted log of {log.TransactionHash} in L1 block {log.BlockNumber} does not decode: {e.Message}", e);
        }
    }

    /// <exception cref="EezFollowerException">The batch does not list exactly the rollups its <c>BatchPosted</c> log lists.</exception>
    public static void EnsurePostedRollups(PostBatch batch, ulong[] posted, in EezL1Log log)
    {
        RollupProofSystems[] listed = batch.RollupIdsWithProofSystems;
        bool same = listed.Length == posted.Length;
        for (int i = 0; same && i < listed.Length; i++)
        {
            same = listed[i].RollupId == posted[i];
        }

        if (!same)
        {
            throw new EezFollowerException($"Batch {log.TransactionHash} in L1 block {log.BlockNumber} lists other rollups than its BatchPosted log.");
        }
    }

    /// <exception cref="L1SourceIncompleteException">The logs of one block number come from two forks of it: the reads straddled a reorg.</exception>
    private static void EnsureOnFork(in EezL1Log log, Hash256 blockHash)
    {
        if (log.BlockHash != blockHash)
        {
            throw new L1SourceIncompleteException(log.BlockNumber, $"The logs of L1 block {log.BlockNumber} come from two forks of it.");
        }
    }

    private static int Compare(EezL1Log a, EezL1Log b) =>
        a.BlockNumber != b.BlockNumber ? a.BlockNumber.CompareTo(b.BlockNumber)
        : a.TransactionIndex != b.TransactionIndex ? a.TransactionIndex.CompareTo(b.TransactionIndex)
        : a.LogIndex.CompareTo(b.LogIndex);
}

/// <summary>The follower cannot go on: L1 settled something it cannot derive.</summary>
public sealed class EezFollowerException(string message, Exception? innerException = null) : Exception(message, innerException);
