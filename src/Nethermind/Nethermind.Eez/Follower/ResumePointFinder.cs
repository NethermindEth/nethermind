// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;

namespace Nethermind.Eez.Follower;

/// <summary>An L1 block that settled our rollup and the L2 block its settlement ended at.</summary>
public sealed record SettledRecord(L1Anchor L1, BlockHeader L2End)
{
    public ulong L1Number => L1.Number;

    public Hash256 L1Hash => L1.Hash;
}

/// <summary>
/// Finds where the follower resumes without storing anything of its own: walking L1 back from its head, the first
/// block whose settlement ends at a block the local chain still has. Only a block's last settled step counts, since
/// that is the commitment L1 stores after the whole block, and a block can hold several batches for our rollup. The
/// same search recovers from an L1 reorganization, which leaves the last surviving settlement just below it.
/// </summary>
public sealed class ResumePointFinder(IEezL1Api l1, IBlockTree blockTree, Address registry, ulong rollupId, ulong deployBlock, ulong scanBlocks)
{
    /// <summary>The topic of the registry log that registers a rollup and its initial commitment.</summary>
    public static readonly Hash256 RollupCreatedTopic = Keccak.Compute("RollupCreated(uint64,address,bytes32)");

    private readonly Hash256 _rollupTopic = L1BatchScanner.RollupTopic(rollupId);

    /// <returns>The initial root our rollup's registration names in L1 blocks <paramref name="fromBlock"/> to <paramref name="toBlock"/>, or <see langword="null"/> when they hold none.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 cannot serve the logs, or returned a log that is not the registration of this rollup.</exception>
    public async Task<Hash256?> FindRegistration(ulong fromBlock, ulong toBlock, CancellationToken token)
    {
        List<EezL1Log> logs = await l1.GetAllLogs(registry, RollupCreatedTopic, _rollupTopic, fromBlock, toBlock, token);
        foreach (EezL1Log log in logs)
        {
            if (log.Address != registry || log.Topics is not [{ } topic, { } rollup, ..] || topic != RollupCreatedTopic || rollup != _rollupTopic
                || log.BlockNumber < fromBlock || log.BlockNumber > toBlock || log.Data is not { Length: Hash256.Size } initialRoot)
            {
                throw new L1SourceIncompleteException(log.BlockNumber, "L1 returned a log that is not the registration of this rollup.");
            }

            return new Hash256(initialRoot);
        }

        return null;
    }

    /// <returns>The last settlement the local chain holds, or <see langword="null"/> when none does.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 cannot serve the search yet, reorganized during it, or returned a log that is not a settlement of this rollup.</exception>
    public async Task<SettledRecord?> Find(ulong l1Head, CancellationToken token)
    {
        await foreach (EezL1Log log in SettlementsDown(l1Head, token))
        {
            if (L1BatchScanner.SettledRootOf(log) is not { } settled || blockTree.FindHeader(new Hash256(settled)) is not { } header || !blockTree.IsMainChain(header))
            {
                continue;
            }

            EezL1Block canonical = await l1.GetBlockByNumber(log.BlockNumber, token)
                ?? throw new L1SourceIncompleteException(log.BlockNumber, $"L1 cannot serve block {log.BlockNumber}.");
            if (canonical.Hash == log.BlockHash)
            {
                return new SettledRecord(canonical.ToAnchor(), header);
            }
        }

        return null;
    }

    /// <summary>
    /// The head and finalized hashes a node without state syncs to, as a consensus client sends them: the last rollup
    /// commitment on L1 as the head, and the last commitment of a finalized L1 block as finalized. While no commitment
    /// is newer than the finalized ones, the head is the last finalized commitment and the commitment before it is
    /// finalized. A head near the L2 tip keeps the snap sync pivot inside the recent state that peers serve.
    /// </summary>
    /// <returns><see langword="null"/> while L1 holds fewer than two different commitments, one of them finalized.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 cannot serve the search yet, or its logs disagree with its blocks.</exception>
    public async Task<(Hash256 Head, Hash256 Finalized)?> FindSyncTarget(CancellationToken token)
    {
        EezL1Block finalized = await l1.GetFinalizedBlock(token) ?? throw new L1SourceIncompleteException(0, "L1 does not report a finalized block.");
        EezL1Block latest = await l1.GetLatestBlock(token) ?? throw new L1SourceIncompleteException(0, "L1 does not report a latest block.");
        Hash256? head = null;
        await foreach (EezL1Log log in SettlementsDown(Math.Max(latest.Number, finalized.Number), token))
        {
            if (L1BatchScanner.SettledRootOf(log) is not { } root) continue;

            Hash256 settled = new(root);
            if (settled == head || (head is not null && log.BlockNumber > finalized.Number)) continue;

            if ((await l1.GetBlockByNumber(log.BlockNumber, token))?.Hash != log.BlockHash)
                throw new L1SourceIncompleteException(log.BlockNumber, $"L1 block {log.BlockNumber} differs from the block of its settlement.");
            if (head is not null) return (head, settled);

            head = settled;
        }

        return null;
    }

    private async IAsyncEnumerable<EezL1Log> SettlementsDown(ulong l1Head, [EnumeratorCancellation] CancellationToken token)
    {
        foreach ((ulong from, ulong to) in RangesDown(l1Head, deployBlock, scanBlocks))
        {
            List<EezL1Log> logs = await l1.GetAllLogs(registry, L1BatchScanner.L2ExecutionPerformedTopic, _rollupTopic, from, to, token);
            Dictionary<ulong, EezL1Log> lastPerBlock = LastPerBlock(logs);
            List<ulong> blocks = [.. lastPerBlock.Keys];
            blocks.Sort();
            for (int i = blocks.Count - 1; i >= 0; i--)
            {
                EezL1Log log = lastPerBlock[blocks[i]];
                if (log.BlockNumber < from || log.BlockNumber > to)
                    throw new L1SourceIncompleteException(log.BlockNumber, $"L1 returned a settlement outside blocks {from} to {to}.");
                if (log.Address != registry || log.Topics is not [{ } topic, { } rollup, ..] || topic != L1BatchScanner.L2ExecutionPerformedTopic || rollup != _rollupTopic)
                    throw new L1SourceIncompleteException(log.BlockNumber, "L1 returned a log that is not a settlement of this rollup.");
                yield return log;
            }
        }
    }

    private static IEnumerable<(ulong From, ulong To)> RangesDown(ulong head, ulong deployBlock, ulong scanBlocks)
    {
        for (ulong to = head; to >= deployBlock;)
        {
            ulong from = to - deployBlock + 1 > scanBlocks ? to - scanBlocks + 1 : deployBlock;
            yield return (from, to);
            if (from == deployBlock) yield break;

            to = from - 1;
        }
    }

    private static Dictionary<ulong, EezL1Log> LastPerBlock(List<EezL1Log> logs)
    {
        Dictionary<ulong, EezL1Log> lastPerBlock = [];
        foreach (EezL1Log log in logs)
        {
            if (!lastPerBlock.TryGetValue(log.BlockNumber, out EezL1Log last)
                || log.TransactionIndex > last.TransactionIndex
                || (log.TransactionIndex == last.TransactionIndex && log.LogIndex > last.LogIndex))
            {
                lastPerBlock[log.BlockNumber] = log;
            }
        }

        return lastPerBlock;
    }
}
