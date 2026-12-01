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
/// next window's anchor. A batch whose anchor L1 settled past, or whose terminal block a reorg replaced, while it was
/// being proven is dropped before submission.
/// </remarks>
internal sealed class RollupXComposer(
    IBlockTree blockTree,
    IRollupXWindows windows,
    AttestationQuorum quorum,
    IQuorumRegistrationReader registrations,
    IPostBatchPoster poster,
    IEezL1Api l1,
    RollupTiming timing,
    ComposerPolicy policy,
    ITimestamper clock,
    ILogManager logManager) : IEezSequencer, IAsyncDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXComposer>();
    private Task _settling = Task.CompletedTask;

    /// <summary>The batch being settled, completed when there is none.</summary>
    internal Task Settling => _settling;

    public Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token)
    {
        if (_settling.IsCompleted && Terminal(heads.Safe, heads.Head) is { } terminal)
        {
            _settling = Settle(heads, heads.Safe, terminal, token);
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

    private async Task Settle(FollowerHeads heads, BlockHeader anchor, ulong terminal, CancellationToken token)
    {
        try
        {
            PreparedWindow window = await windows.Prepare(anchor, terminal, token);
            EezL1Block parent = await NextL1Block(token);
            BundleTarget target = new(parent.Number + 1, parent.Timestamp + timing.L1BlockTimeMs / 1000);
            ProveRequest request = await windows.Bind(window, parent, quorum.ProofSystems, token);
            Attestation[] attestations = await quorum.Attest(request, await registrations.Read(quorum.Attesters, token), target, token);
            PostBatch batch = AttestationQuorum.Attested(request.Batch, request.RollupId, attestations);
            SignedPostBatch signed = await poster.Sign(EezCalldata.EncodePostAndVerifyBatch(batch), request.RollupX!.Sidecar, token);

            TimeSpan wait = DateTimeOffset.FromUnixTimeSeconds((long)target.Timestamp) - TimeSpan.FromMilliseconds(timing.SubmissionSlackMs) - clock.UtcNowOffset;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            if (Stale(heads, window) is { } reason)
            {
                if (_logger.IsInfo) _logger.Info($"Batch {signed.Hash} is dropped: {reason} while it was proven.");
                return;
            }

            ulong block = await poster.Submit([signed.Raw], target, token);
            Hash256 settles = window.Blocks[^1].Hash!;
            PostResult result = await poster.Observe(signed.Hash, block, target, settles.ValueHash256, token);
            if (result.Outcome == PostOutcome.Settled)
            {
                if (_logger.IsInfo) _logger.Info($"Batch {signed.Hash} settled L2 blocks {anchor.Number + 1}-{terminal} in L1 block {result.L1Block} with {attestations.Length} proofs.");
            }
            else if (_logger.IsWarn) _logger.Warn($"Batch {signed.Hash} settling L2 block {terminal} missed L1 block {block}: {result.Outcome}.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"Settling L2 blocks {anchor.Number + 1}-{terminal} failed; the next window retries: {e.Message}");
        }
    }

    /// <returns>Why the batch no longer settles what it was proven for, or <see langword="null"/> while it still does.</returns>
    private string? Stale(FollowerHeads heads, PreparedWindow window)
    {
        Block terminal = window.Blocks[^1];
        return heads.Safe.Hash != window.Anchor.Hash ? $"L1 settled past block {window.Anchor.Number}"
            : blockTree.FindHeader(terminal.Number, BlockTreeLookupOptions.RequireCanonical)?.Hash != terminal.Hash ? $"a reorg replaced block {terminal.Number}"
            : null;
    }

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
    public async ValueTask DisposeAsync() => await _settling;
}
