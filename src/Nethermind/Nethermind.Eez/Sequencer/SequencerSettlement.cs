// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Logging;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// What every sequencer does with a batch once its spec has built it: keep the ledger of posted batches in step with the
/// follower's cursor, collect the attesters' proofs, post the batch and record what became of it.
/// </summary>
public sealed class SequencerSettlement(
    OptimisticLedger ledger,
    AttestationQuorum quorum,
    IPostBatchPoster poster,
    IWitnessRecorder witnesses,
    ILogManager logManager,
    IPostedBatchObserver? observer = null)
{
    private readonly ILogger _logger = logManager.GetClassLogger<SequencerSettlement>();
    private ulong _lastCursor;

    /// <summary>Brings the ledger up to the cursor at the start of a slot.</summary>
    /// <param name="l1Followed">An L1 block the follower has read, so a batch the observer saw settle at or below it and
    /// the cursor has not reached did not stay on L1.</param>
    /// <returns>Whether the slot may post: not while a batch above the cursor is unsettled, and not in the slot that
    /// recovers from a failed one, since a second batch from the same cursor would revert.</returns>
    public bool BeginSlot(FollowerHeads heads, ulong l1Followed)
    {
        ulong cursor = heads.Safe.Number;
        if (cursor < _lastCursor) ledger.RollBack(cursor);

        _lastCursor = cursor;
        ledger.ConfirmThrough(cursor);
        ledger.ExpireUnconfirmed(cursor, l1Followed);
        witnesses.ForgetThrough(heads.Finalized.Number);
        if (ledger.TakeFailed(cursor) is { } failed)
        {
            observer?.Failed(failed.Batch.SyncHeight);
            if (_logger.IsWarn) _logger.Warn($"The batch settling L2 block {failed.Batch.SyncHeight} did not settle{(failed.SlotSkipped ? " in its skipped slot" : "")}; the next slot posts again.");
            return false;
        }

        if (ledger.Blocks(cursor))
        {
            if (_logger.IsDebug) _logger.Debug($"A batch above the cursor {cursor} is still unsettled; the slot posts nothing.");
            return false;
        }

        return true;
    }

    /// <inheritdoc cref="OptimisticLedger.Outstanding"/>
    public PostedBatch? Outstanding(ulong cursor) => ledger.Outstanding(cursor);

    /// <inheritdoc cref="OptimisticLedger.Release"/>
    public bool Release(PostedBatch batch) => ledger.Release(batch.SyncHeight);

    /// <summary>
    /// Proves <paramref name="request"/> with the quorum, posts it with the blobs it carries, if any, and follows it to L1
    /// in the background.
    /// </summary>
    /// <param name="last">The block the batch settles.</param>
    /// <param name="following">Signed L1 transactions that go in the bundle right after the batch.</param>
    public async Task Settle(ProveRequest request, QuorumRegistration registration, BlockHeader last, BundleTarget target, CancellationToken token,
        IReadOnlyList<byte[]>? following = null)
    {
        Attestation[] attestations = await quorum.Attest(request, registration, target, token);
        PostBatch attested = AttestationQuorum.Attested(request.Batch, request.RollupId, attestations);
        SignedPostBatch signed = await poster.Sign(EezCalldata.EncodePostAndVerifyBatch(attested), request.Blobs?.Sidecar, token);
        ledger.Begin(new PostedBatch(last.Number, signed.Hash, last, target));
        _ = Follow(signed, last.Number, last.Hash!, target, following, token);
    }

    private async Task Follow(SignedPostBatch signed, ulong height, Hash256 settles, BundleTarget target, IReadOnlyList<byte[]>? following,
        CancellationToken token)
    {
        try
        {
            ulong block = await poster.Submit(signed, target, token, following);
            PostResult result = await poster.Observe(signed.Hash, block, target, settles.ValueHash256, token);
            if (result.Outcome == PostOutcome.Settled)
            {
                ledger.MarkSettled(height, result.L1Block);
                observer?.Settled(height, result.L1Block);
                if (_logger.IsInfo) _logger.Info($"Batch {signed.Hash} settled L2 block {height} in L1 block {result.L1Block}.");
            }
            else
            {
                observer?.NotSettled(height, result.Outcome switch
                {
                    PostOutcome.SlotSkipped => PostFailure.SlotSkipped,
                    PostOutcome.Missed => PostFailure.Missed,
                    _ => PostFailure.Landed,
                });
                ledger.MarkFailed(height, result.Outcome == PostOutcome.SlotSkipped);
                if (_logger.IsWarn) _logger.Warn($"Batch {signed.Hash} settling L2 block {height} missed L1 block {block}: {result.Outcome}.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            observer?.NotSettled(height, PostFailure.Refused);
            ledger.MarkFailed(height, false);
            if (_logger.IsWarn) _logger.Warn($"Batch {signed.Hash} settling L2 block {height} was not posted: {e.Message}");
        }
    }
}

/// <summary>Learns what became of each posted batch, for state a sequencer keeps per batch.</summary>
public interface IPostedBatchObserver
{
    /// <summary>The observer saw the batch settling <paramref name="syncHeight"/> land in <paramref name="l1Block"/>.</summary>
    void Settled(ulong syncHeight, ulong l1Block);

    /// <summary>
    /// The observer saw the batch settling <paramref name="syncHeight"/> fail for <paramref name="failure"/>; called before
    /// the ledger marks it failed, so the reason is known when a slot takes the failure.
    /// </summary>
    void NotSettled(ulong syncHeight, PostFailure failure);

    /// <summary>The batch settling <paramref name="syncHeight"/> did not settle, and the blocks it carried are posted again.</summary>
    void Failed(ulong syncHeight);
}

/// <summary>Why a posted batch did not settle.</summary>
public enum PostFailure
{
    /// <summary>L1 or the relay refused the batch before it could land.</summary>
    Refused,

    /// <summary>The target L1 block was built without the batch.</summary>
    Missed,

    /// <summary>The batch landed without settling its Sync block.</summary>
    Landed,

    /// <summary>The batch's pinned L1 block was built at another timestamp.</summary>
    SlotSkipped,
}
