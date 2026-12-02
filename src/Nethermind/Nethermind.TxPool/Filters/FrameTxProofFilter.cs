// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.TxPool.Filters;

/// <summary>
/// Rejects an EIP-8141 frame transaction one of whose proof frames targets a verifier precompile and proves a claim
/// that does not hold.
/// </summary>
/// <remarks>
/// EIP-8141 § Acceptance Algorithm: such a claim depends on no state, so it is evaluated directly, in frame order,
/// stopping at the first that does not hold. It can never hold at any future head, so pooling and gossiping one only
/// spends peer work on a payload every conforming client must reject. Proof frames with a contract verifier run in the
/// validation-prefix simulation instead.
/// Must run after <see cref="MalformedTxFilter"/>, which guarantees the frame list is structurally well-formed, and
/// last among the incoming filters: verification costs elliptic-curve or hash work per claim, so the cheap state
/// filters must reject what they can before any of it is spent on a payload.
/// Records <see cref="TxFilteringState.FrameProofsVerified"/> so a downstream filter can assert pre-verification
/// from what ran rather than from this filter's position in the chain.
/// A gossiped transaction's verification yields between claims to block processing and to this node's block
/// building, and is deferred, as <see cref="FrameTxSimulationFilter"/> defers its simulation. A verifier this node cannot
/// run, such as a missing native leanSPHINCS backend, defers the transaction without a verdict.
/// Verifier runs that succeeded are remembered by verifier and resolved input, so resubmitting the same proofs beside one
/// altered frame costs only the altered frame's verification. The gas each claim needs is checked at the current head.
/// </remarks>
/// <param name="verifierPrecompiles">Resolves a verifier precompile; the node's own by default.</param>
/// <param name="aggregateCoverage">For a node aggregating its mempool, which can build such a transaction into a block:
/// whether held, verified EIP-8288 proofs cover a transaction's stripped proof frames. A stripped frame, as an EIP-8437
/// proof wrapper or a reorged block hands it, is then admitted once EIP-8288 is active, and only while that coverage is
/// held: EIP-8437 readmits a reorged transaction with omitted proofs only with it.</param>
internal sealed class FrameTxProofFilter(
    IChainHeadSpecProvider specProvider,
    ILogger logger,
    IChainHeadInfoProvider? headInfo = null,
    Func<Address, IPrecompile?>? verifierPrecompiles = null,
    Func<Transaction, bool>? aggregateCoverage = null)
    : IIncomingTxFilter
{
    private const int HeldClaimCacheSize = 4096;

    private readonly LruKeyCache<ValueHash256> _heldClaims = new(HeldClaimCacheSize, nameof(FrameTxProofFilter));
    private readonly Func<bool>? _blockWorkInProgress = headInfo is null ? null : () => headInfo.IsProcessingBlock || headInfo.IsBuildingBlock;

    public AcceptTxResult Accept(Transaction tx, ref TxFilteringState state, TxHandlingOptions txHandlingOptions)
    {
        if (!tx.SupportsFrames || tx.Frames is not [{ IsProof: true }, ..])
        {
            state.FrameProofsVerified = true; // vacuously: there is no claim to evaluate
            return AcceptTxResult.Accepted;
        }

        IReleaseSpec spec = specProvider.GetCurrentHeadSpec();
        if (spec.IsEip8288Enabled && CountDependencies(tx) > Eip8288Constants.MaxSigsPerTx)
        {
            if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, {TxPoolErrorMessages.TooManyAggregatedDependencies}.");
            return AcceptTxResult.Invalid.WithMessage(TxPoolErrorMessages.TooManyAggregatedDependencies);
        }

        if (FrameTxValidation.HasStrippedProof(tx))
        {
            // Missing coverage is unavailability, not an invalid proof, so it is not counted as one.
            if (aggregateCoverage is null || !spec.IsEip8288Enabled || !aggregateCoverage(tx))
            {
                if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, {TxPoolErrorMessages.AggregateNotCovered}.");
                return AcceptTxResult.AggregateNotCovered;
            }

            Eip8288Dependencies.MarkAggregated(tx);
        }

        bool local = (txHandlingOptions & TxHandlingOptions.PersistentBroadcast) != 0;
        bool valid;
        bool preempted;
        string? error;
        try
        {
            valid = FrameTxProofVerifier.VerifyPrecompileClaims(tx, spec, local || state.ReAddedFromReorg ? null : _blockWorkInProgress, out preempted, out error, verifierPrecompiles, _heldClaims);
        }
        catch (NativeLeanBackendException e)
        {
            // A fault of this node, not a verdict on the transaction, so it is deferred rather than charged to the peer.
            Interlocked.Increment(ref Metrics.FrameTxProofVerificationsUnavailable);
            if (logger.IsDebug) logger.Debug($"Deferred frame transaction {tx.Hash}, its proof verification is unavailable: {e.Message}");
            return AcceptTxResult.FrameSimulationDeferred.WithMessage(TxPoolErrorMessages.FrameProofVerificationUnavailable);
        }

        // A verification that yielded to this node's own block work is deferred, not charged to the sending peer.
        state.FrameValidationRan = !preempted;
        if (!valid)
        {
            if (preempted)
            {
                Interlocked.Increment(ref Metrics.FrameTxProofVerificationsPreempted);
                state.FrameValidationYielded = !tx.CarriesBlobs;
                if (logger.IsTrace) logger.Trace($"Deferred frame transaction {tx.Hash}, its proof verification yielded to block processing or building.");
                return AcceptTxResult.FrameSimulationDeferred.WithMessage(TxPoolErrorMessages.FrameProofVerificationDeferred);
            }

            Metrics.PendingTransactionsFrameTxProofInvalid++;
            // The EIP-8288 id does not cover an aggregatable proof, so a valid copy must not be shadowed by this rejection,
            // including that of a stripped copy a reorg re-adds.
            state.SidecarRejected = FrameTxId.OmitsAProof(tx, spec);
            if (logger.IsTrace) logger.Trace($"Skipped adding transaction {tx.ToString("  ")}, {error}.");
            return error == FrameTxValidation.ProofClaimDoesNotHold
                ? AcceptTxResult.FrameTxProofClaimDoesNotHold
                : AcceptTxResult.Invalid.WithMessage(error!);
        }

        state.FrameProofsVerified = true;
        return AcceptTxResult.Accepted;
    }

    /// <summary>The distinct EIP-8288 dependencies of <paramref name="tx"/>'s aggregatable proof frames, which
    /// <c>MAX_SIGS_PER_TX</c> bounds per transaction at admission, never per aggregate.</summary>
    private static int CountDependencies(Transaction tx)
    {
        HashSet<AggregatedDependency>? dependencies = null;
        ValueHash256? sigHash = null;
        foreach (TxFrame frame in tx.Frames!)
        {
            if (!Eip8288Dependencies.IsAggregatable(frame)) continue;
            ValueHash256 msg = frame.ProvesSigHash ? sigHash ??= FrameTxSigHash.ComputeValue(tx) : new ValueHash256(frame.GetProofMsg());
            (dependencies ??= []).Add(Eip8288Dependencies.Map(new ValueHash256(frame.GetProofKey()), msg));
        }

        return dependencies?.Count ?? 0;
    }
}
