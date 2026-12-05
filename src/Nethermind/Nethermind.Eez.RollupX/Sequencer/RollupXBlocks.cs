// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Sequencer;

/// <summary>Produces the RollupX sequencer's blocks and commits each as the head.</summary>
internal interface IRollupXBlocks
{
    /// <summary>The child of <paramref name="parent"/> on the L2 grid, committed as the head.</summary>
    /// <param name="empty">Whether the block holds no pool transaction, as every Sync position does.</param>
    /// <param name="l1">The latest L1 block, which bounds the L1 history the block may import.</param>
    Task<BlockHeader> Produce(BlockHeader parent, bool empty, EezL1Block l1, FollowerHeads heads, CancellationToken token);
}

/// <summary>
/// Builds each block as followers derive it: at a scheduled history position the 0x46 import of the consecutive L1
/// blocks after the parent's endpoint up to the delayed cutoff comes first, the PREVRANDAO follows the selected origin,
/// and pool transactions within the DA and gas budget follow. A pool transaction that does not execute fails the block
/// strictly, so the block is built again without the pool.
/// </summary>
internal sealed class RollupXBlocks(
    SequencedBlocks blocks,
    LiveBlockProducer pool,
    IDerivedHeaderRules headerRules,
    NativeParentHistory parents,
    NativeCanonicalHistory l1History,
    EezChainRules rules,
    ulong chainId,
    Address beneficiary,
    ILogManager logManager) : IRollupXBlocks
{
    private readonly ILogger _logger = logManager.GetClassLogger<RollupXBlocks>();
    private readonly NativeHistorySchedule _schedule = new(rules.Schedule!.GenesisTimestamp, rules.Schedule.BlockIntervalSeconds,
        rules.Schedule.SyncIntervalBlocks, rules.NativeHistoryOffset);

    public async Task<BlockHeader> Produce(BlockHeader parent, bool empty, EezL1Block l1, FollowerHeads heads, CancellationToken token)
    {
        L1Anchor anchor = l1.ToAnchor() with { ParentHash = l1.ParentHash };
        byte[]? import = await History(parent, anchor, token);
        byte[][] prefix = import is null ? [] : [import];
        byte[][] transactions = empty ? prefix : [.. prefix, .. Pool(parent, import is null ? 0 : EezConstants.L1HistoryTxGasCap)];
        try
        {
            return await blocks.Sync(parent, Derived(transactions, anchor), heads);
        }
        catch (EezSettlementException e) when (transactions.Length > prefix.Length)
        {
            if (_logger.IsWarn) _logger.Warn($"Block {parent.Number + 1} does not execute with its pool transactions; it is produced without them: {e.Message}");
            return await blocks.Sync(parent, Derived(prefix, anchor), heads);
        }
    }

    private DerivedBlock Derived(byte[][] transactions, L1Anchor anchor) =>
        new(beneficiary, [], transactions) { NativeOriginFromParent = true, NativeHistoryAnchor = anchor };

    /// <returns>The encoded history import of the child of <paramref name="parent"/>, or <see langword="null"/> when it imports nothing.</returns>
    private async Task<byte[]?> History(BlockHeader parent, L1Anchor anchor, CancellationToken token)
    {
        ulong timestamp = parent.Timestamp + rules.Schedule!.BlockIntervalSeconds;
        ulong cutoff = _schedule.SourceCutoff(timestamp);
        if (timestamp - cutoff != _schedule.Delay) return null;

        NativeHistoryState state = parents.ReadParent(parent);
        ulong first = state.Imported ? state.Endpoint + 1 : Math.Max(state.Endpoint, 1);
        NativeL1HeaderChain chain = await l1History.Prepare(state.Endpoint, anchor, token);
        ulong last = Math.Min(chain.Select(cutoff).Number, first + NativeHistoryCall.MaxHashes - 1);
        if (first > last) return null;

        NativeHistoryBlock[] imported = new NativeHistoryBlock[last - first + 1];
        for (int i = 0; i < imported.Length; i++)
        {
            ulong number = first + (ulong)i;
            imported[i] = new NativeHistoryBlock(number, chain.At(number).Hash);
        }

        return NativeHistoryEnvelope.CreateBlocks(chainId, imported).Encode();
    }

    /// <summary>The pool transactions within the DA budget whose gas limits together fit the block besides <paramref name="reservedGas"/>.</summary>
    private byte[][] Pool(BlockHeader parent, ulong reservedGas)
    {
        (BlockHeader header, _) = headerRules.Build(parent, beneficiary, [], Keccak.Zero);
        ulong gas = header.GasLimit > reservedGas ? header.GasLimit - reservedGas : 0;
        List<byte[]> selected = [];
        foreach (MempoolTransaction candidate in pool.Pool(parent, header))
        {
            Transaction transaction = candidate.Transaction;
            if (transaction.GasLimit > gas) continue;
            gas -= transaction.GasLimit;
            selected.Add(Rlp.Encode(transaction, RlpBehaviors.SkipTypedWrapping));
        }

        return [.. selected];
    }
}
