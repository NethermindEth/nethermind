// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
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
    private readonly Hash256 _rollupTopic = L1BatchScanner.RollupTopic(rollupId);

    /// <returns>The last settlement the local chain holds, or <see langword="null"/> when none does.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 cannot serve the search yet, or reorganized during it.</exception>
    public async Task<SettledRecord?> Find(ulong l1Head, CancellationToken token)
    {
        foreach ((ulong from, ulong to) in RangesDown(l1Head, deployBlock, scanBlocks))
        {
            List<EezL1Log> logs = await l1.GetAllLogs(registry, L1BatchScanner.L2ExecutionPerformedTopic, _rollupTopic, from, to, token);
            if (await LastHeld(logs, token) is { } record) return record;
        }

        return null;
    }

    /// <summary>
    /// The last rollup commitment of a finalized L1 block and the commitment before it. A node without state syncs to
    /// the first and takes the second as finalized, so the state it downloads is at or below a commitment L1 finalized.
    /// </summary>
    /// <returns><see langword="null"/> while L1 has finalized fewer than two different commitments.</returns>
    /// <exception cref="L1SourceIncompleteException">L1 cannot serve the search yet, or its logs disagree with its blocks.</exception>
    public async Task<(Hash256 Head, Hash256 Finalized)?> FindSyncTarget(CancellationToken token)
    {
        EezL1Block finalized = await l1.GetFinalizedBlock(token) ?? throw new L1SourceIncompleteException(0, "L1 does not report a finalized block.");
        Hash256? head = null;
        foreach ((ulong from, ulong to) in RangesDown(finalized.Number, deployBlock, scanBlocks))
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
                if (L1BatchScanner.SettledRootOf(log) is not { } root) continue;

                Hash256 settled = new(root);
                if (settled == head) continue;

                if ((await l1.GetBlockByNumber(log.BlockNumber, token))?.Hash != log.BlockHash)
                    throw new L1SourceIncompleteException(log.BlockNumber, $"L1 block {log.BlockNumber} differs from the block of its settlement.");
                if (head is not null) return (head, settled);

                head = settled;
            }
        }

        return null;
    }

    internal static IEnumerable<(ulong From, ulong To)> RangesDown(ulong head, ulong deployBlock, ulong scanBlocks)
    {
        for (ulong to = head; to >= deployBlock;)
        {
            ulong from = to - deployBlock + 1 > scanBlocks ? to - scanBlocks + 1 : deployBlock;
            yield return (from, to);
            if (from == deployBlock) yield break;

            to = from - 1;
        }
    }

    internal static Dictionary<ulong, EezL1Log> LastPerBlock(List<EezL1Log> logs)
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

    private async Task<SettledRecord?> LastHeld(List<EezL1Log> logs, CancellationToken token)
    {
        Dictionary<ulong, EezL1Log> lastPerBlock = LastPerBlock(logs);
        List<ulong> blocks = [.. lastPerBlock.Keys];
        blocks.Sort();
        for (int i = blocks.Count - 1; i >= 0; i--)
        {
            EezL1Log log = lastPerBlock[blocks[i]];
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
}
