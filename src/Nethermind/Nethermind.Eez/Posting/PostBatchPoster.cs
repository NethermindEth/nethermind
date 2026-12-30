// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Data;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Sequencer;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;

namespace Nethermind.Eez.Posting;

/// <summary>A signed <c>postAndVerifyBatch</c> transaction, ready to submit.</summary>
public sealed record SignedPostBatch(byte[] Raw, Hash256 Hash, ulong Nonce, UInt256 Tip, UInt256 MaxFee);

public enum PostOutcome
{
    /// <summary>The batch landed and L1 now stores the Sync block it settles.</summary>
    Settled,

    /// <summary>The batch did not land, or landed without settling the Sync block.</summary>
    Failed,

    /// <summary>The batch's pinned L1 block was built at another timestamp, so the slot was never there to land in.</summary>
    SlotSkipped,
}

/// <summary>What became of a batch, and the L1 block it landed in or missed.</summary>
public readonly record struct PostResult(PostOutcome Outcome, ulong L1Block);

/// <summary>Signs, submits and follows the batches the sequencer posts to L1.</summary>
public interface IPostBatchPoster
{
    /// <summary>Signs with the poster's confirmed nonce, so a batch that failed in the mempool is replaced, not queued behind.</summary>
    /// <param name="sidecar">The DA sidecar a RollupX batch selects, carried as an EIP-4844 transaction.</param>
    /// <exception cref="L1SourceIncompleteException">L1 does not serve the poster's nonce or the base fee yet.</exception>
    Task<SignedPostBatch> Sign(byte[] calldata, ShardBlobNetworkWrapper? sidecar, CancellationToken token);

    /// <param name="following">Any L1 transactions that must land after the batch, in order.</param>
    Task<ulong> Submit(SignedPostBatch batch, BundleTarget target, CancellationToken token, IReadOnlyList<byte[]>? following = null);

    /// <summary>Waits until the batch lands, or its target block passes without it.</summary>
    Task<PostResult> Observe(Hash256 postBatch, ulong targetBlock, BundleTarget target, ValueHash256 settles, CancellationToken token);
}

/// <summary>
/// Posts batches the way the reference composer does. The transaction is an EIP-1559 call to the registry with the
/// poster's pending nonce, a gas limit of the whole postBatch budget and a fee cap of twice the base fee plus the tip.
/// A bundle goes to the builder pinned to its block and timestamp, so it lands whole in its slot or not at all; a
/// builder without <c>eth_sendBundle</c> falls back to sending each transaction to the mempool, in order, which loses
/// that atomicity, unless <see cref="PostingSettings.BundlesOnly"/> refuses it. A batch counts as settled only when L1
/// stores the Sync block it settles, whatever the receipt says.
/// </summary>
public sealed class PostBatchPoster(
    IL1PostingApi posting,
    IEezL1Api l1,
    ITxSigner signer,
    PostingSettings settings,
    ILogManager logManager,
    ITimestamper clock,
    RollupTiming timing,
    IEezL1Api? targetL1 = null) : IPostBatchPoster
{
    private const int MethodNotFound = -32601;
    private const int TargetReadAttempts = 3;

    /// <summary>How much a replacement must pay over the transaction it replaces, above the mempool's 10% minimum.</summary>
    private const ulong ReplacementBumpPercent = 115;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly ILogger _logger = logManager.GetClassLogger<PostBatchPoster>();
    private readonly Hash256 _rollupTopic = L1BatchScanner.RollupTopic(settings.RollupId);
    private volatile bool _bundlesUnsupported = !settings.HasBuilder;
    private readonly LruCache<ulong, (UInt256 Tip, UInt256 MaxFee)> _pendingFees = new(16, nameof(PostBatchPoster));
    private readonly Lock _pendingFeesLock = new();

    public async Task<SignedPostBatch> Sign(byte[] calldata, ShardBlobNetworkWrapper? sidecar, CancellationToken token)
    {
        byte[][]? blobs = sidecar?.Blobs;
        Task<ulong?> nonceRead = posting.GetNonce(settings.Poster, token);
        Task<EezL1Block?> latestRead = l1.GetLatestBlock(token);
        Task<UInt256?> blobFeeRead = blobs is null ? Task.FromResult<UInt256?>(null) : posting.GetBlobBaseFee(token);
        await Task.WhenAll(nonceRead, latestRead, blobFeeRead);
        ulong nonce = await nonceRead ?? throw new L1SourceIncompleteException(0, $"L1 does not serve the nonce of poster {settings.Poster}.");
        UInt256 baseFee = (await latestRead)?.BaseFeePerGas ?? throw new L1SourceIncompleteException(0, "L1 does not serve the latest base fee.");
        UInt256? blobFee = blobs is null ? null
            : UInt256.Max((await blobFeeRead ?? throw new L1SourceIncompleteException(0, "L1 does not serve the blob base fee.")) * 2, UInt256.One);
        (UInt256 tip, UInt256 maxFee) = Fees(nonce, baseFee * 2 + settings.PriorityFee);
        Transaction transaction = new()
        {
            Type = TxType.EIP1559,
            ChainId = settings.ChainId,
            Nonce = nonce,
            To = settings.Registry,
            Value = UInt256.Zero,
            Data = calldata,
            GasLimit = settings.GasLimit,
            GasPrice = tip,
            DecodedMaxFeePerGas = maxFee,
            SenderAddress = settings.Poster,
        };
        if (blobs is not null)
        {
            transaction.Type = TxType.Blob;
            transaction.MaxFeePerBlobGas = blobFee;
            transaction.BlobVersionedHashes = IBlobProofsManager.For(sidecar!.Version).ComputeHashes(sidecar);
        }

        if (!signer.TrySign(transaction))
        {
            throw new EezSequencerException($"The poster key {settings.Poster} did not sign the batch.");
        }

        byte[] raw = MempoolTxDecoder.Instance.Encode(new MempoolTransaction(transaction, sidecar), RlpBehaviors.SkipTypedWrapping);
        Hash256 hash = blobs is null ? Keccak.Compute(raw) : Keccak.Compute(TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping));
        return new SignedPostBatch(raw, hash, nonce, tip, maxFee);
    }

    /// <remarks>Commits to each blob once: the versioned hashes the batch's public inputs bind come from the same commitments.</remarks>
    internal static (ShardBlobNetworkWrapper Sidecar, Hash256[] VersionedHashes) Sidecar(byte[][] blobs, ProofVersion version)
    {
        IBlobProofsManager proofs = IBlobProofsManager.For(version);
        ShardBlobNetworkWrapper sidecar = proofs.AllocateWrapper(blobs);
        proofs.ComputeProofsAndCommitments(sidecar);
        byte[][] hashes = proofs.ComputeHashes(sidecar);
        Hash256[] versionedHashes = new Hash256[hashes.Length];
        for (int i = 0; i < hashes.Length; i++) versionedHashes[i] = new Hash256(hashes[i]);
        return (sidecar, versionedHashes);
    }

    /// <summary>
    /// The fees of a batch at <paramref name="nonce"/>. A batch that failed in the mempool may still be pending at the
    /// same nonce, so a new one there pays enough more to replace it.
    /// </summary>
    private (UInt256 Tip, UInt256 MaxFee) Fees(ulong nonce, UInt256 maxFee)
    {
        UInt256 tip = settings.PriorityFee;
        if (_pendingFees.TryGet(nonce, out (UInt256 Tip, UInt256 MaxFee) last))
        {
            tip = UInt256.Max(tip, Bumped(last.Tip));
            maxFee = UInt256.Max(maxFee, Bumped(last.MaxFee));
        }

        return (tip, UInt256.Max(maxFee, tip));
    }

    private static UInt256 Bumped(in UInt256 fee) => fee * ReplacementBumpPercent / 100 + 1;

    public async Task<ulong> Submit(SignedPostBatch batch, BundleTarget target, CancellationToken token, IReadOnlyList<byte[]>? following = null)
    {
        ulong block = target.IsPinned ? target.Block : await NextTarget(token);
        try
        {
            byte[][] bundle = following is null ? [batch.Raw] : [batch.Raw, .. following];
            await Send(batch, bundle, block, target, token);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or DataException or JsonException or OperationCanceledException)
        {
            if (_logger.IsWarn) _logger.Warn($"Submission for L1 block {block} lost its response. Waiting for L1 settlement: {e.Message}");
        }

        return block;
    }

    private async Task<ulong> NextTarget(CancellationToken token)
    {
        for (int attempt = 1; attempt < TargetReadAttempts; attempt++)
        {
            try
            {
                return await ReadTarget(token);
            }
            catch (Exception e) when (!token.IsCancellationRequested
                && e is HttpRequestException or DataException or JsonException or OperationCanceledException or L1SourceIncompleteException)
            {
                if (_logger.IsDebug) _logger.Debug($"Retrying the L1 head for an unpinned submission: {e.Message}");
                await Task.Delay(PollInterval, token);
            }
        }

        return await ReadTarget(token);
    }

    private async Task<ulong> ReadTarget(CancellationToken token)
    {
        EezL1Block latest = await (targetL1 ?? l1).GetLatestBlock(token)
            ?? throw new L1SourceIncompleteException(0, "L1 does not report its latest block.");
        long childTimestampMs = checked((long)latest.Timestamp * 1000 + timing.L1BlockTimeMs);
        bool canReachChild = clock.UtcNowOffset.ToUnixTimeMilliseconds() + timing.SubmissionSlackMs <= childTimestampMs;
        return latest.Number + (canReachChild ? 1UL : 2UL);
    }

    private async Task Send(SignedPostBatch batch, IReadOnlyList<byte[]> bundle, ulong block, BundleTarget target, CancellationToken token)
    {
        if (!_bundlesUnsupported)
        {
            RpcAnswer<object> answer = await posting.SendBundle(bundle, block, target, token);
            if (!answer.IsError) return;

            if (answer.ErrorCode != MethodNotFound)
            {
                throw new PostException($"The builder refused the bundle for L1 block {block}: {answer.ErrorMessage}");
            }

            // Without the mempool to fall back on, the builder is asked again for the next batch, as it may serve bundles by then.
            if (settings.BundlesOnly)
            {
                throw new PostException($"The builder does not serve eth_sendBundle, and the batch for L1 block {block} must not land unpinned.");
            }

            _bundlesUnsupported = true;
            if (_logger.IsWarn) _logger.Warn("The builder does not serve eth_sendBundle; batches go to the mempool, without atomicity or a slot pin.");
        }

        if (settings.BundlesOnly)
        {
            throw new PostException($"No builder takes bundles, and the batch for L1 block {block} must not land unpinned.");
        }

        // Only a batch sent to the mempool can still be pending at its nonce; a bundle is gone once its block passes.
        lock (_pendingFeesLock)
        {
            (UInt256 tip, UInt256 maxFee) = _pendingFees.Get(batch.Nonce);
            _pendingFees.Set(batch.Nonce, (UInt256.Max(tip, batch.Tip), UInt256.Max(maxFee, batch.MaxFee)));
        }
        for (int i = 0; i < bundle.Count; i++)
        {
            RpcAnswer<Hash256> sent = await posting.SendRawTransaction(bundle[i], token);
            if (sent.IsError && i == 0)
            {
                throw new PostException($"L1 refused the postBatch transaction: {sent.ErrorMessage}");
            }

            if (sent.IsError && _logger.IsWarn) _logger.Warn($"L1 refused transaction {i} of the bundle for block {block}: {sent.ErrorMessage}");
        }
    }

    public async Task<PostResult> Observe(Hash256 postBatch, ulong targetBlock, BundleTarget target, ValueHash256 settles, CancellationToken token)
    {
        while (true)
        {
            try
            {
                if (await posting.GetReceipt(postBatch, token) is { } receipt)
                {
                    bool settled = receipt.Status == 1 && await Settled(receipt, settles, token);
                    return new PostResult(settled ? PostOutcome.Settled : PostOutcome.Failed, receipt.BlockNumber);
                }

                if (await Missed(postBatch, targetBlock, target, token) is { } missed)
                {
                    return new PostResult(missed, targetBlock);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug($"Reading what became of batch {postBatch} failed; reading again: {e.Message}");
            }

            await Task.Delay(PollInterval, token);
        }
    }

    private async Task<bool> Settled(EezL1Receipt receipt, ValueHash256 settles, CancellationToken token)
    {
        EezL1Log[] logs = await l1.GetLogs(settings.Registry, L1BatchScanner.L2ExecutionPerformedTopic, _rollupTopic, receipt.BlockNumber, receipt.BlockNumber, token)
            ?? throw new L1SourceIncompleteException(receipt.BlockNumber, $"L1 does not serve the logs of block {receipt.BlockNumber}.");
        foreach (EezL1Log log in logs)
        {
            if (log.BlockHash == receipt.BlockHash && L1BatchScanner.SettledRootOf(log) == settles) return true;
        }

        return false;
    }

    private async Task<PostOutcome?> Missed(Hash256 postBatch, ulong targetBlock, BundleTarget target, CancellationToken token)
    {
        if (!target.IsPinned)
        {
            EezL1Block? latest = await l1.GetLatestBlock(token);
            return latest?.Number > targetBlock ? PostOutcome.Failed : null;
        }

        if (await l1.GetBlockByNumber(targetBlock, token) is not { } block || Array.IndexOf(block.Transactions ?? [], postBatch) >= 0)
        {
            return null;
        }

        return block.Timestamp == target.Timestamp ? PostOutcome.Failed : PostOutcome.SlotSkipped;
    }
}

/// <summary>How the sequencer posts its batches.</summary>
/// <param name="BundlesOnly">Whether a batch goes only as a bundle pinned to its slot, never to the mempool, since in another block it reverts.</param>
public sealed record PostingSettings(ulong ChainId, Address Registry, ulong RollupId, Address Poster, UInt256 PriorityFee, ulong GasLimit, bool HasBuilder,
    bool BundlesOnly = false);

/// <summary>L1 refused a batch transaction outright.</summary>
public sealed class PostException(string message) : Exception(message);
