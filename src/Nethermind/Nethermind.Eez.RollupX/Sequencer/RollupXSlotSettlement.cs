// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Eez.Composer;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Proving;
using Nethermind.Logging;

namespace Nethermind.Eez.Sequencer;

/// <summary>Settles what the RollupX sequencer produced, through the common ledger, quorum and poster.</summary>
internal interface IRollupXSlotSettlement
{
    /// <inheritdoc cref="SequencerSettlement.BeginSlot"/>
    bool BeginSlot(FollowerHeads heads, ulong l1Followed);

    /// <inheritdoc cref="SequencerSettlement.Outstanding"/>
    PostedBatch? Outstanding(ulong cursor);

    /// <inheritdoc cref="SequencerSettlement.Release"/>
    bool Release(PostedBatch batch);

    /// <summary>Proves and posts the blob batch settling the blocks after <paramref name="cursor"/> up to <paramref name="sync"/>, posted after <paramref name="parent"/>.</summary>
    Task Settle(BlockHeader cursor, BlockHeader sync, EezL1Block parent, BundleTarget target, CancellationToken token);
}

/// <summary>
/// A batch settles at most <paramref name="maxBlocks"/> blocks, ending on the Sync grid, and as many as one attester
/// session takes and one blob transaction carries.
/// </summary>
internal sealed class RollupXSlotSettlement(
    IRollupXWindows windows,
    AttestationQuorum quorum,
    IQuorumRegistrationReader registrations,
    SequencerSettlement settlement,
    ulong syncInterval,
    ulong maxBlocks,
    ILogManager logManager,
    IRollupXCrossChain? crossChain = null) : IRollupXSlotSettlement
{
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXSlotSettlement>();

    public bool BeginSlot(FollowerHeads heads, ulong l1Followed) => settlement.BeginSlot(heads, l1Followed);

    public PostedBatch? Outstanding(ulong cursor) => settlement.Outstanding(cursor);

    public bool Release(PostedBatch batch) => settlement.Release(batch);

    public async Task Settle(BlockHeader cursor, BlockHeader sync, EezL1Block parent, BundleTarget target, CancellationToken token)
    {
        CrossChainAttempt? attempt = crossChain?.Open(cursor.Number, sync.Number);
        ulong terminal = attempt?.Height ?? Math.Min(sync.Number, cursor.Number + maxBlocks) / syncInterval * syncInterval;
        if (terminal <= cursor.Number) return;
        if (terminal - cursor.Number > maxBlocks)
            throw new EezSequencerException($"Sync block {terminal} with cross-chain groups is more than {maxBlocks} blocks above the cursor {cursor.Number}.");

        QuorumRegistration registration = await registrations.Read(quorum.Attesters, token);
        if (registration.Threshold > registration.Registered)
            throw new EezSequencerException($"The threshold of {registration.Threshold} is not reachable with {registration.Registered} registered provers.");

        SessionQuorum sessions = await SessionQuorum.Read(quorum.Attesters, registration, syncInterval, _logger, token);
        PreparedWindow window = await windows.Prepare(cursor, terminal, sessions.UpperBound, token);
        if (attempt is not null && window.Blocks[^1].Hash != attempt.Sync.Hash)
            throw new EezSequencerException($"The window above {cursor.Number} does not end at Sync block {attempt.Height} with cross-chain groups.");
        (ProveRequest request, QuorumRegistration asked) = await windows.Bind(window, parent, target, sessions, quorum.ProofSystems, token,
            attempt is null ? null : new CrossChainContent(attempt.Content.Messages, attempt.L1Parent));
        BlockHeader last = window.Blocks[checked((int)(request.ToBlock - cursor.Number)) - 1].Header;
        await settlement.Settle(request, asked, last, target, token, attempt?.Content.Inbound);
    }
}
