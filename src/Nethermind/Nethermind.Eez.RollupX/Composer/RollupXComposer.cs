// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez.Composer;

/// <param name="SettleBlocks">How many blocks above what L1 settled make a batch due.</param>
/// <param name="MaxBlocks">The most blocks one batch settles.</param>
/// <param name="SyncInterval">The Sync block cadence a batch must end on.</param>
internal sealed record ComposerPolicy(ulong SettleBlocks, ulong MaxBlocks, ulong SyncInterval, TimeSpan PollInterval);

/// <summary>
/// Settles a RollupX chain another node sequences, one batch at a time. Once <see cref="ComposerPolicy.SettleBlocks"/>
/// blocks stand above the follower's safe head, it settles them up to the latest Sync block in reach: it gathers their
/// witnesses, waits for the next L1 block, has the attesters sign the batch posted after it and submits the batch
/// <see cref="RollupTiming.SubmissionSlackMs"/> before its slot.
/// </summary>
/// <remarks>
/// What L1 settled is the follower's safe head whoever posted it, so a batch another composer lands first only moves the
/// next window's anchor. A window whose anchor the registry no longer holds as the root on the L1 block the batch is
/// posted after is not proven, which catches a batch landing there before the follower has processed it. A batch whose
/// anchor L1 settled past, or whose terminal block a reorg replaced, while it was being proven is dropped before
/// submission, and the attempt ends as soon as the follower's safe head leaves the anchor. A submitted batch is watched
/// until its own receipt tells whether it settled, since another composer may settle the same window, but no more than
/// <see cref="ObservedSlots"/> L1 slots past its target; a builder that has not answered by the slot is not waited for.
/// A window is as long as the attesters take in one session and its blobs fit in one transaction.
/// </remarks>
internal sealed class RollupXComposer(
    IBlockTree blockTree,
    IRollupXWindows windows,
    AttestationQuorum quorum,
    IQuorumRegistrationReader registrations,
    IPostBatchPoster poster,
    IEezL1Api l1,
    Address registry,
    RollupTiming timing,
    ComposerPolicy policy,
    ITimestamper clock,
    ILogManager logManager) : IEezSequencer, IAsyncDisposable
{
    /// <summary>How many L1 slots past its target a submitted batch is watched for.</summary>
    private const uint ObservedSlots = 4;

    private readonly ILogger _logger = logManager.GetClassLogger<RollupXComposer>();
    private Task _settling = Task.CompletedTask;
    private CancellationTokenSource? _attempt;
    private Hash256? _anchor;

    /// <summary>The batch being settled, completed when there is none.</summary>
    internal Task Settling => _settling;

    public Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token)
    {
        if (!_settling.IsCompleted)
        {
            if (heads.Safe.Hash != _anchor) _attempt!.Cancel();
        }
        else if (Terminal(heads.Safe, heads.Head) is { } terminal)
        {
            _attempt?.Dispose();
            _attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            _anchor = heads.Safe.Hash;
            _settling = Settle(heads, heads.Safe, terminal, _attempt.Token, token);
        }

        return Task.FromResult(clock.UtcNowOffset + policy.PollInterval);
    }

    /// <returns>The Sync block a batch settles to, or <see langword="null"/> while none is due.</returns>
    internal ulong? Terminal(BlockHeader safe, BlockHeader head)
    {
        ulong settled = safe.Number, top = head.Number;
        if (top < settled + policy.SettleBlocks) return null;
        ulong terminal = Math.Min(top, settled + policy.MaxBlocks) / policy.SyncInterval * policy.SyncInterval;
        return terminal > settled ? terminal : null;
    }

    /// <param name="token">Cancelled when the follower's safe head leaves the anchor before submission, or the node stops.</param>
    /// <param name="stopping">Cancelled when the node stops.</param>
    private async Task Settle(FollowerHeads heads, BlockHeader anchor, ulong terminal, CancellationToken token, CancellationToken stopping)
    {
        try
        {
            QuorumRegistration registration = await registrations.Read(quorum.Attesters, token);
            if (registration.Threshold > registration.Registered)
                throw new EezSequencerException($"The threshold of {registration.Threshold} is not reachable with {registration.Registered} registered provers.");

            SessionQuorum sessions = await SessionQuorum.Read(quorum.Attesters, registration, policy.SyncInterval, _logger, token);
            PreparedWindow window = await windows.Prepare(anchor, terminal, sessions.UpperBound, token);
            EezL1Block parent = await NextL1Block(token);
            BundleTarget target = new(parent.Number + 1, parent.Timestamp + timing.L1BlockTimeMs / 1000);
            (ProveRequest request, QuorumRegistration asked) = await windows.Bind(window, parent, target, sessions, quorum.ProofSystems, token);
            Block settles = window.Blocks[checked((int)(request.ToBlock - anchor.Number)) - 1];
            if (await RootAt(parent.Hash, request.RollupId, token) is var root && root != anchor.Hash)
            {
                if (_logger.IsInfo) _logger.Info($"L2 blocks {anchor.Number + 1}-{settles.Number} are not proven: the registry holds {root} as the root at L1 block {parent.Number}.");
                return;
            }

            Attestation[] attestations = await quorum.Attest(request, asked, target, token);
            PostBatch batch = AttestationQuorum.Attested(request.Batch, request.RollupId, attestations);
            SignedPostBatch signed = await poster.Sign(EezCalldata.EncodePostAndVerifyBatch(batch), request.RollupX!.Sidecar, token);

            TimeSpan wait = DateTimeOffset.FromUnixTimeSeconds((long)target.Timestamp) - TimeSpan.FromMilliseconds(timing.SubmissionSlackMs) - clock.UtcNowOffset;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            if (Stale(heads, anchor, settles) is { } reason)
            {
                if (_logger.IsInfo) _logger.Info($"Batch {signed.Hash} is dropped: {reason} while it was proven.");
                return;
            }

            ulong block = target.Block;
            using (CancellationTokenSource sending = CancellationTokenSource.CreateLinkedTokenSource(stopping))
            {
                sending.CancelAfter(Until(target.Timestamp, 0));
                try
                {
                    block = await poster.Submit(signed, target, sending.Token);
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                    if (_logger.IsWarn) _logger.Warn($"The builder did not answer for batch {signed.Hash} by its slot; L1 tells whether it landed.");
                }
            }

            using CancellationTokenSource observing = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            observing.CancelAfter(Until(target.Timestamp, ObservedSlots));
            PostResult result;
            try
            {
                result = await poster.Observe(signed.Hash, block, target, settles.Hash!.ValueHash256, observing.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                if (_logger.IsWarn) _logger.Warn($"Batch {signed.Hash} is given up: L1 showed no outcome {ObservedSlots} slots after L1 block {block}.");
                return;
            }

            if (result.Outcome == PostOutcome.Settled)
            {
                if (_logger.IsInfo) _logger.Info($"Batch {signed.Hash} settled L2 blocks {anchor.Number + 1}-{settles.Number} in L1 block {result.L1Block} with {attestations.Length} proofs.");
            }
            else if (_logger.IsWarn) _logger.Warn($"Batch {signed.Hash} settling L2 block {settles.Number} missed L1 block {block}: {result.Outcome}.");
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            if (_logger.IsDebug) _logger.Debug($"Settling L2 blocks {anchor.Number + 1}-{terminal} stopped with the node.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_logger.IsInfo) _logger.Info($"Settling L2 blocks {anchor.Number + 1}-{terminal} ends: the follower saw L1 settle past block {anchor.Number}.");
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Settling L2 blocks {anchor.Number + 1}-{terminal} failed; the next window retries: {e.Message}");
        }
    }

    /// <returns>How long until <paramref name="slots"/> L1 slots past <paramref name="timestamp"/>, or zero once that passed.</returns>
    private TimeSpan Until(ulong timestamp, uint slots)
    {
        TimeSpan left = DateTimeOffset.FromUnixTimeSeconds((long)timestamp) + TimeSpan.FromMilliseconds(timing.L1BlockTimeMs * slots) - clock.UtcNowOffset;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <returns>Why the batch no longer settles what it was proven for, or <see langword="null"/> while it still does.</returns>
    private string? Stale(FollowerHeads heads, BlockHeader anchor, Block terminal) =>
        heads.Safe.Hash != anchor.Hash ? $"L1 settled past block {anchor.Number}"
        : blockTree.FindHeader(terminal.Number, BlockTreeLookupOptions.RequireCanonical)?.Hash != terminal.Hash ? $"a reorg replaced block {terminal.Number}"
        : null;

    /// <returns>The L2 block the registry holds as the rollup's root on L1 block <paramref name="block"/>.</returns>
    private async Task<Hash256> RootAt(Hash256 block, ulong rollupId, CancellationToken token) =>
        await l1.Call(registry, QuorumRegistrationReader.RollupsCall(rollupId), block, token) is { Length: >= 64 } rollup
            ? new Hash256(rollup.AsSpan(32, 32))
            : throw new L1SourceIncompleteException(0, $"L1 does not serve the root of rollup {rollupId} on block {block}.");

    /// <summary>The first L1 block after the latest one now, so the batch has the whole slot to be proven in.</summary>
    private async Task<EezL1Block> NextL1Block(CancellationToken token)
    {
        ulong? seen = null;
        while (true)
        {
            if (await l1.GetLatestBlock(token) is { } latest)
            {
                if (seen is { } number && latest.Number > number) return latest;
                seen ??= latest.Number;
            }

            await Task.Delay(policy.PollInterval / 10, token);
        }
    }

    /// <summary>Waits for the batch being settled to stop, which cancelling the driver ends.</summary>
    public async ValueTask DisposeAsync()
    {
        await _settling;
        _attempt?.Dispose();
    }
}
