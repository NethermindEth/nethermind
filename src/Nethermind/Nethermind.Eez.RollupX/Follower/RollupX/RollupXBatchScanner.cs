// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Eez.Follower.RollupX;

/// <summary>
/// Finds what L1 settled for a RollupX rollup. Settling blocks are found as under rollup0. Within one, each batch is
/// credited by <see cref="CarrierAttribution"/>, which also reads the entries L1 skipped from <c>L2TxSkipped</c>; of
/// several anchor-only no-op batches from one root, only the earliest settles, and none when a richer batch from that root
/// settles too, since they would all name the same L2 range. A batch's blobs are read only once it is known to settle
/// us, so the blobs of a batch for another rollup, or of one that failed, never hold the follower back. The slot's blobs
/// are read and verified at most once per scan, however many of its batches settle us, and are not kept after it.
/// </summary>
public sealed class RollupXBatchScanner(IEezL1Api l1, IL1BlobSource blobs, Address registry, ulong rollupId, ILogManager logManager) : IL1BatchScanner
{
    public static readonly Hash256 L2TxSkippedTopic = Keccak.Compute("L2TxSkipped(uint256,bytes)");

    private readonly L1BatchScanner _settlingBlocks = new(l1, registry, rollupId, logManager);
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXBatchScanner>();

    /// <inheritdoc/>
    /// <remarks>
    /// Every post that lists our rollup in the range is decoded before any block of the range is settled, also in a block
    /// that settled nothing for us, so a post of ours that does not decode stops the follower as it stops the upstream scan.
    /// </remarks>
    /// <exception cref="EezFollowerException">A post of ours in the range does not decode as the batch its log lists.</exception>
    public async Task<L1SettlingBlock[]> FindSettlingBlocks(ulong fromBlock, ulong toBlock, CancellationToken token)
    {
        L1SettlingBlock[] blocks = await _settlingBlocks.FindSettlingBlocks(fromBlock, toBlock, token);
        Hash256? decodedTransaction = null;
        foreach (EezL1Log log in await l1.GetAllLogs(registry, L1BatchScanner.BatchPostedTopic, null, fromBlock, toBlock, token))
        {
            if (log.TransactionHash == decodedTransaction || Array.IndexOf(L1BatchScanner.PostedRollupIds(log, validate: false), rollupId) < 0)
            {
                continue;
            }

            Decode(await Transaction(log, token), log);
            decodedTransaction = log.TransactionHash;
        }

        return blocks;
    }

    public async Task<ScannedBatch[]> Scan(L1SettlingBlock block, EezL1Block header, CancellationToken token)
    {
        List<Posted> posted = await Batches(block, await SkippedEntries(block, token), token);
        List<L1Batch> batches = [with(posted.Count)];
        foreach (Posted batch in posted)
        {
            batches.Add(batch.Batch);
        }

        ClaimedChain[] claims = new ClaimedChain[posted.Count];
        for (int i = 0; i < posted.Count; i++) claims[i] = posted[i].Claim;
        (L1Settlement[] settlements, int[] superseded) = RollupXSettlementAttribution.Attribute(batches, claims, block.Roots);
        if (_logger.IsInfo)
        {
            foreach (int index in superseded)
                _logger.Info($"Batch {posted[index].Batch.TransactionHash} in L1 block {block.Number} only re-anchors {claims[index].CurrentRoot}, which another batch settles.");
        }
        ScannedBatch[] result = new ScannedBatch[posted.Count];
        SlotBlobs slotBlobs = new(blobs, header);
        for (int i = 0; i < result.Length; i++)
        {
            L1Batch batch = settlements[i].IsEmpty ? posted[i].Batch : await WithBlobs(posted[i], slotBlobs, token);
            result[i] = new ScannedBatch(batch, settlements[i]);
        }

        return result;
    }

    /// <summary>The entry indexes L1 skipped, per transaction index of <paramref name="block"/>.</summary>
    private async Task<Dictionary<ulong, HashSet<ulong>>> SkippedEntries(L1SettlingBlock block, CancellationToken token)
    {
        List<EezL1Log> logs = await l1.GetAllLogs(registry, L2TxSkippedTopic, null, block.Number, block.Number, token);
        Dictionary<ulong, HashSet<ulong>> skipped = [];
        foreach (EezL1Log log in logs)
        {
            if (log.BlockHash != block.Hash)
            {
                throw new L1SourceIncompleteException(block.Number, $"The logs of L1 block {block.Number} come from two forks of it.");
            }

            if (log.Topics is not [_, { } index])
            {
                continue;
            }

            UInt256 entry = new(index.Bytes, isBigEndian: true);
            if (entry <= ulong.MaxValue)
            {
                if (!skipped.TryGetValue(log.TransactionIndex, out HashSet<ulong>? entries))
                {
                    skipped[log.TransactionIndex] = entries = [];
                }

                entries.Add((ulong)entry);
            }
        }

        return skipped;
    }

    /// <summary>The direct <c>postAndVerifyBatch</c> calls of <paramref name="block"/>, in transaction order.</summary>
    /// <param name="skipped">The entry indexes L1 skipped, per transaction index.</param>
    private async Task<List<Posted>> Batches(L1SettlingBlock block, Dictionary<ulong, HashSet<ulong>> skipped, CancellationToken token)
    {
        List<Posted> batches = [with(block.BatchLogs.Length)];
        foreach (EezL1Log log in block.BatchLogs)
        {
            if (batches.Count > 0 && batches[^1].Batch.TransactionHash == log.TransactionHash)
            {
                continue;
            }

            EezL1Transaction transaction = await Transaction(log, token);
            if (Decode(transaction, log) is { } decoded)
            {
                L1Batch batch = L1Batch.Of(decoded, ReadOnlyMemory<byte>.Empty, rollupId, log.BlockNumber, log.BlockHash, log.TransactionHash, log.TransactionIndex);
                ClaimedChain claim = ClaimedChain.Of(decoded, rollupId, skipped.GetValueOrDefault(log.TransactionIndex) ?? []);
                batches.Add(new Posted(batch, decoded, transaction.Input, transaction.BlobVersionedHashes ?? [], claim));
            }
        }

        return batches;
    }

    /// <exception cref="L1SourceIncompleteException">L1 reorganized the block or cannot serve the transaction yet.</exception>
    private async Task<EezL1Transaction> Transaction(EezL1Log log, CancellationToken token)
    {
        EezL1Transaction transaction = await l1.GetTransactionByBlockHashAndIndex(log.BlockHash, log.TransactionIndex, token)
            ?? throw new L1SourceIncompleteException(log.BlockNumber, $"L1 block {log.BlockHash} has no transaction {log.TransactionIndex}.");
        return transaction.Hash == log.TransactionHash
            ? transaction
            : throw new L1SourceIncompleteException(log.BlockNumber, $"Transaction {log.TransactionIndex} of L1 block {log.BlockHash} is not {log.TransactionHash}: L1 reorganized during the scan.");
    }

    /// <returns>The batch, or <see langword="null"/> when the <c>BatchPosted</c> log does not list our rollup; such a post is not decoded.</returns>
    /// <exception cref="EezFollowerException">The log does not decode, or our post does not decode as the batch it lists.</exception>
    private PostBatch? Decode(EezL1Transaction transaction, EezL1Log log)
    {
        ulong[] posted = L1BatchScanner.PostedRollupIds(log, validate: false);
        if (Array.IndexOf(posted, rollupId) < 0)
        {
            return null;
        }

        PostBatch decoded;
        try
        {
            decoded = EezCalldata.DecodePostedBatch(transaction.Input, validate: false);
        }
        catch (EezAbiException e)
        {
            throw new EezFollowerException($"Batch {log.TransactionHash} in L1 block {log.BlockNumber} posts rollup {rollupId} with calldata that does not decode: {e.Message}", e);
        }

        L1BatchScanner.EnsurePostedRollups(decoded, posted, log);
        return decoded;
    }

    /// <summary>The batch with the stream its blobs carry, which must be exactly every blob of its transaction, in order.</summary>
    /// <exception cref="EezFollowerException">
    /// The batch settled our rollup with calldata that is not the canonical encoding of the batch, which the upstream
    /// deriver refuses to apply, or without carrying its stream in its blobs.
    /// </exception>
    private async Task<L1Batch> WithBlobs(Posted posted, SlotBlobs slotBlobs, CancellationToken token)
    {
        PostBatch decoded = posted.Decoded;
        if (!EezCalldata.EncodePostAndVerifyBatch(decoded).AsSpan().SequenceEqual(posted.Input))
        {
            throw new EezFollowerException($"Batch {posted.Batch.TransactionHash} settled rollup {rollupId} with calldata that is not the canonical encoding of its batch.");
        }

        Hash256[] versionedHashes = posted.VersionedHashes;
        if (decoded.CallData.Length != 0 || versionedHashes.Length == 0 || !RollupXPostBatchProfile.SelectsEveryBlob(decoded.BlobIndices, versionedHashes.Length))
        {
            throw new EezFollowerException(
                $"Batch {posted.Batch.TransactionHash} settled rollup {rollupId} without carrying its stream in every blob of its transaction, in order, and no calldata.");
        }

        byte[][] carried = await slotBlobs.Select(versionedHashes, token);
        try
        {
            return posted.Batch with { DaStream = BlobStream.Unpack(carried) };
        }
        catch (EezSettlementException e)
        {
            throw new EezFollowerException($"Batch {posted.Batch.TransactionHash} settled rollup {rollupId} with blobs that do not unpack: {e.Message}", e);
        }
    }

    private sealed record Posted(L1Batch Batch, PostBatch Decoded, byte[] Input, Hash256[] VersionedHashes, ClaimedChain Claim);

    /// <summary>The blobs of one L1 block's slot, read on the first request of one scan and reused for its other batches.</summary>
    private sealed class SlotBlobs(IL1BlobSource source, EezL1Block header)
    {
        private IReadOnlyDictionary<Hash256, byte[]>? _byHash;

        /// <returns>The blobs <paramref name="versionedHashes"/> commit to, in their order.</returns>
        /// <exception cref="L1SourceIncompleteException">The slot does not serve every blob of the transaction.</exception>
        public async Task<byte[][]> Select(Hash256[] versionedHashes, CancellationToken token)
        {
            _byHash ??= await source.GetSlotBlobs(header, token);
            return BlobSelection.Select(_byHash, versionedHashes)
                ?? throw new L1SourceIncompleteException(header.Number, $"The beacon node does not serve every blob L1 block {header.Number} carried.");
        }
    }
}
