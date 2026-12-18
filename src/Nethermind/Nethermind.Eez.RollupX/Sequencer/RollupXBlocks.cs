// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Sequencer;

/// <summary>Produces the RollupX sequencer's blocks and commits each as the head.</summary>
internal interface IRollupXBlocks
{
    /// <summary>The child of <paramref name="parent"/> on the L2 grid, committed as the head.</summary>
    /// <param name="empty">Whether the block holds no pool transaction, as every Sync position does.</param>
    /// <param name="l1">The latest L1 block, which bounds the L1 history the block may import.</param>
    /// <param name="crossChain">The 0x45 suffix of a Sync block with cross-chain groups, after its history import.</param>
    Task<BlockHeader> Produce(BlockHeader parent, bool empty, EezL1Block l1, FollowerHeads heads, CancellationToken token, byte[][]? crossChain = null);

    /// <summary>The PREVRANDAO the child of <paramref name="parent"/> carries when produced with <paramref name="l1"/>: that of its selected L1 origin.</summary>
    Task<Hash256> PrevRandao(BlockHeader parent, EezL1Block l1, CancellationToken token);
}

/// <summary>
/// Builds each block as followers derive it: at a scheduled history position the 0x46 import of the consecutive L1
/// blocks after the parent's endpoint up to the delayed cutoff comes first, the PREVRANDAO follows the selected origin,
/// and pool transactions follow as the upstream payload builder takes them, within the block's gas and the DA budget of
/// its Sync interval. The block is first executed to pick its pool transactions, then built strictly with them.
/// </summary>
internal sealed class RollupXBlocks(
    SequencedBlockCommitter blocks,
    NativeDerivedBlockExecutor executor,
    ITxSource pool,
    RollupXSequencingDa da,
    IDerivedHeaderRules headerRules,
    NativeParentHistory parents,
    NativeCanonicalHistory l1History,
    EezChainRules rules,
    ulong chainId,
    Address beneficiary) : IRollupXBlocks
{
    private readonly NativeHistorySchedule _schedule = new(rules.Schedule!.GenesisTimestamp, rules.Schedule.BlockIntervalSeconds,
        rules.Schedule.SyncIntervalBlocks, rules.NativeHistoryOffset);

    public async Task<BlockHeader> Produce(BlockHeader parent, bool empty, EezL1Block l1, FollowerHeads heads, CancellationToken token, byte[][]? crossChain = null)
    {
        L1Anchor anchor = l1.ToAnchor() with { ParentHash = l1.ParentHash };
        byte[]? import = await History(parent, anchor, token);
        byte[][] prefix = import is null ? [] : [import];
        if (empty) return await blocks.Sync(parent, Derived(SyncTransactions(prefix, crossChain), anchor), heads);

        int limit = da.BlockLimit(parent, parent.Timestamp + rules.Schedule!.BlockIntervalSeconds, l1.Number);
        byte[][] candidates = Candidates(parent);
        if (candidates.Length == 0) return await blocks.Sync(parent, Derived(prefix, anchor), heads);

        RollupXPoolSelection selection = new(prefix.Length, limit,
            RollupXSequencingDa.EmptyBlockBytes + (import is null ? 0 : RollupXSequencingDa.Item(import.Length)));
        using (IDerivedBlockSession session = executor.BeginPoolSession(selection))
        {
            await session.ExecuteAsync(parent, Derived([.. prefix, .. candidates], anchor), token);
        }

        return await blocks.Sync(parent, Derived([.. prefix, .. selection.Taken(candidates)], anchor), heads);
    }

    public async Task<Hash256> PrevRandao(BlockHeader parent, EezL1Block l1, CancellationToken token)
    {
        L1Anchor anchor = l1.ToAnchor() with { ParentHash = l1.ParentHash };
        NativeHistoryState state = parents.ReadParent(parent);
        NativeL1HeaderChain chain = await l1History.Prepare(state.Endpoint, anchor, token);
        ulong origin = Imports(parent, state, chain) is { } imports ? imports.Last : state.Endpoint;
        return new Hash256(chain.At(origin).PrevRandao);
    }

    /// <summary>A Sync block's transactions: its history import first, then its cross-chain suffix.</summary>
    internal static byte[][] SyncTransactions(byte[][] prefix, byte[][]? crossChain) => crossChain is null ? prefix : [.. prefix, .. crossChain];

    private DerivedBlock Derived(byte[][] transactions, L1Anchor anchor) =>
        new(beneficiary, [], transactions) { NativeOriginFromParent = true, NativeHistoryAnchor = anchor };

    /// <returns>The encoded history import of the child of <paramref name="parent"/>, or <see langword="null"/> when it imports nothing.</returns>
    private async Task<byte[]?> History(BlockHeader parent, L1Anchor anchor, CancellationToken token)
    {
        ulong timestamp = parent.Timestamp + rules.Schedule!.BlockIntervalSeconds;
        ulong cutoff = _schedule.SourceCutoff(timestamp);
        if (timestamp - cutoff != _schedule.Delay) return null;

        NativeHistoryState state = parents.ReadParent(parent);
        NativeL1HeaderChain chain = await l1History.Prepare(state.Endpoint, anchor, token);
        if (Imports(parent, state, chain) is not { } range) return null;
        (ulong first, ulong last) = range;

        NativeHistoryBlock[] imported = new NativeHistoryBlock[last - first + 1];
        for (int i = 0; i < imported.Length; i++)
        {
            ulong number = first + (ulong)i;
            imported[i] = new NativeHistoryBlock(number, chain.At(number).Hash);
        }

        return NativeHistoryEnvelope.CreateBlocks(chainId, imported).Encode();
    }

    /// <returns>The L1 blocks the child of <paramref name="parent"/> imports, or <see langword="null"/> when it imports none.</returns>
    private (ulong First, ulong Last)? Imports(BlockHeader parent, in NativeHistoryState state, NativeL1HeaderChain chain)
    {
        ulong timestamp = parent.Timestamp + rules.Schedule!.BlockIntervalSeconds;
        ulong cutoff = _schedule.SourceCutoff(timestamp);
        if (timestamp - cutoff != _schedule.Delay) return null;

        ulong first = state.Imported ? state.Endpoint + 1 : Math.Max(state.Endpoint, 1);
        ulong last = Math.Min(chain.Select(cutoff).Number, first + NativeHistoryCall.MaxHashes - 1);
        return first > last ? null : (first, last);
    }

    /// <summary>The pool's transactions for the child of <paramref name="parent"/>, in the order the pool offers them, as many as a block's V0 columns hold.</summary>
    private byte[][] Candidates(BlockHeader parent)
    {
        (BlockHeader header, _) = headerRules.Build(parent, beneficiary, [], Keccak.Zero);
        List<byte[]> candidates = [];
        foreach (MempoolTransaction candidate in pool.GetTransactions(parent, header, header.GasLimit, null, filterSource: true))
        {
            candidates.Add(Rlp.Encode(candidate.Transaction, RlpBehaviors.SkipTypedWrapping));
            if (candidates.Count == OperationsPayload.MaxTransactionsPerBlock) break;
        }

        return [.. candidates];
    }
}
