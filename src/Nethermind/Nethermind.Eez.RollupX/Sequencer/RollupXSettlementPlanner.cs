// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Logging;

namespace Nethermind.Eez.Sequencer;

/// <summary>Whether a RollupX slot settles, as the upstream settlement policy decides it.</summary>
internal interface IRollupXSettlementPolicy
{
    /// <summary>The preparation hint for the slot whose Sync block lands at <paramref name="slot"/>'s height on <paramref name="parent"/>.</summary>
    /// <exception cref="EezSequencerException">The snapshot is unavailable; the opportunity is deferred.</exception>
    Task<bool> ShouldPrepare(FollowerHeads heads, BlockHeader parent, RollupXSlot slot, CancellationToken token);

    /// <summary>The final decision for a batch settling up to the block at <paramref name="terminal"/> on the chain of <paramref name="tip"/>, posted for <paramref name="target"/>.</summary>
    /// <param name="l1Number">The L1 block the batch is posted after.</param>
    /// <exception cref="EezSequencerException">The snapshot is unavailable; nothing is posted.</exception>
    Task<bool> IsDue(FollowerHeads heads, BlockHeader tip, ulong terminal, BundleTarget target, ulong l1Number, CancellationToken token);
}

/// <summary>
/// Feeds the settlement policy one canonical view: the anchor of the safe head, the pending blocks' activity and DA
/// bytes, and the blobs one posting carries at the target. The hint never creates a drain; only a real candidate does.
/// Callers ask only while no batch above the cursor is unsettled.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/composer/policy.rs:168,854.</remarks>
internal sealed class RollupXSettlementPlanner(
    RollupXPolicyConfig config,
    IRollupXSettlementAnchors anchors,
    IBlockTree blockTree,
    NativeL1Rules l1Rules,
    ulong k,
    ILogManager logManager) : IRollupXSettlementPolicy
{
    /// <summary>The most blocks one window holds: the operations format's block count.</summary>
    /// <remarks>rX:crates/eez-composer/src/composer/config.rs:114.</remarks>
    public const ulong MaxWindowBlocks = uint.MaxValue;

    private readonly ILogger _logger = logManager.GetClassLogger<RollupXSettlementPlanner>();
    private readonly RollupXPolicyState _state = new();
    private readonly RollupXActivityIndex _activity = new();

    internal RollupXPolicyState State => _state;

    public async Task<bool> ShouldPrepare(FollowerHeads heads, BlockHeader parent, RollupXSlot slot, CancellationToken token)
    {
        SettlementAnchor anchor = await anchors.Current(heads, token);
        if (slot.Height <= parent.Number) throw SchedulingSnapshot.Unavailable("planning terminal already built");
        if (slot.Height < anchor.Endpoint.Number) throw SchedulingSnapshot.Unavailable("planning target below anchor");

        ulong blocks = slot.Height - anchor.Endpoint.Number;
        bool bounded = blocks <= MaxWindowBlocks;
        if (bounded) UpdateActivity(anchor, parent);
        SchedulingSnapshot snapshot = new(anchor, slot.Height, slot.Timestamp, bounded ? _activity.LatestPure : null,
            bounded ? Guard(() => _activity.EstimatedStreamBytes(null)) : null, WindowLimitDue(blocks), EffectiveBlobs(slot.Timestamp, slot.Parent.Number),
            BlobStream.DataBytesPerBlob);
        DueReasons reasons = Guard(() => _state.PreparationReasons(config, snapshot));
        if (_logger.IsInfo) _logger.Info($"Slot of Sync block {slot.Height}: preparation hint {reasons} over {blocks} unsettled blocks.");
        return reasons != DueReasons.None;
    }

    public async Task<bool> IsDue(FollowerHeads heads, BlockHeader tip, ulong terminal, BundleTarget target, ulong l1Number, CancellationToken token)
    {
        SettlementAnchor anchor = await anchors.Current(heads, token);
        BlockHeader candidate = Ancestor(tip, terminal);
        if (candidate.Number <= anchor.Endpoint.Number) throw SchedulingSnapshot.Unavailable("candidate does not settle above the anchor");

        BlockHeader parent = blockTree.FindHeader(candidate.ParentHash!, BlockTreeLookupOptions.None)
            ?? throw SchedulingSnapshot.Unavailable($"the parent of candidate {candidate.Number} is unavailable");
        UpdateActivity(anchor, parent);
        L2Endpoint endpoint = Endpoint(candidate);
        ulong logical = candidate.Number - anchor.Endpoint.Number;
        ulong? estimate = logical <= MaxWindowBlocks ? Guard(() => _activity.EstimatedStreamBytes((ulong)RollupXSequencingDa.BlockBytes(Block(candidate.Hash!)))) : null;
        SchedulingSnapshot snapshot = new(anchor, candidate.Number, target.Timestamp, _activity.LatestPure, estimate, WindowLimitDue(logical),
            EffectiveBlobs(target.Timestamp, l1Number), BlobStream.DataBytesPerBlob);
        PolicyDecision decision = Guard(() => _state.Evaluate(config, snapshot, endpoint, null, Coverage(anchor, endpoint)));
        if (_logger.IsInfo)
            _logger.Info($"Settlement policy for L2 blocks {anchor.Endpoint.Number + 1}-{candidate.Number}: {decision.Reasons}, " +
                $"{decision.UnsettledBlocks} unsettled, {decision.SettlementAgeMs} ms since the last settlement, {estimate?.ToString() ?? "unbounded"} stream bytes.");
        return decision.IsDue;
    }

    /// <remarks>rX:crates/eez-composer/src/composer/policy.rs:914.</remarks>
    private DrainCoverage Coverage(SettlementAnchor anchor, L2Endpoint candidate)
    {
        if (_state.Drain is not { } drain) return DrainCoverage.Pending;
        L2Endpoint? canonical = drain.Endpoint.Number <= anchor.Endpoint.Number
            ? blockTree.FindHeader(drain.Endpoint.Number, BlockTreeLookupOptions.RequireCanonical) is { } header ? Endpoint(header) : null
            : drain.Endpoint.Number == candidate.Number ? candidate : _activity.EndpointAt(drain.Endpoint.Number);
        return canonical switch
        {
            { } found when found != drain.Endpoint => DrainCoverage.Replaced,
            not null when drain.Endpoint.Number <= anchor.Endpoint.Number => DrainCoverage.Covered,
            _ => DrainCoverage.Pending,
        };
    }

    private void UpdateActivity(SettlementAnchor anchor, BlockHeader parent) =>
        _activity.Update(anchor.Endpoint, Endpoint(parent), hash =>
        {
            Block block = Block(new Hash256(hash));
            return new BlockActivity(Endpoint(block.Header), block.ParentHash!.ValueHash256, (ulong)RollupXSequencingDa.BlockBytes(block), PureTransactions(block));
        });

    /// <summary>The ordinary transactions of <paramref name="block"/>; none when it holds a cross-chain system transaction.</summary>
    internal static int PureTransactions(Block block)
    {
        int pure = 0;
        foreach (Transaction transaction in block.Transactions)
        {
            if (transaction.Type == EezConstants.NativeSystemTxType) return 0;
            if (!transaction.IsEezSystemTransaction()) pure++;
        }

        return pure;
    }

    /// <summary>Whether one more Sync interval would exceed the window ceiling.</summary>
    private bool WindowLimitDue(ulong blocks) => blocks > MaxWindowBlocks - k;

    private ulong EffectiveBlobs(ulong timestamp, ulong l1Number) => Math.Min(l1Rules.PostingBlobLimit(timestamp, l1Number), RollupXWindows.MaxBlobsPerTransaction);

    private BlockHeader Ancestor(BlockHeader tip, ulong number)
    {
        BlockHeader header = tip;
        while (header.Number > number)
        {
            header = blockTree.FindHeader(header.ParentHash!, BlockTreeLookupOptions.None) ?? throw SchedulingSnapshot.Unavailable($"the ancestor of {header.Number} is unavailable");
        }

        return header.Number == number ? header : throw SchedulingSnapshot.Unavailable($"block {number} is above the tip {tip.Number}");
    }

    private Block Block(Hash256 hash) =>
        blockTree.FindBlock(hash, BlockTreeLookupOptions.None) ?? throw SchedulingSnapshot.Unavailable($"pending block {hash} is unavailable");

    private static L2Endpoint Endpoint(BlockHeader header) => new(header.Number, header.Hash!.ValueHash256);

    private static T Guard<T>(Func<T> evaluate)
    {
        try
        {
            return evaluate();
        }
        catch (OverflowException)
        {
            throw SchedulingSnapshot.Unavailable("settlement policy arithmetic overflow");
        }
    }
}
