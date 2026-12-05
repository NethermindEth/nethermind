// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class RollupXFollowerRules(IEezL1Api l1, IBlockTree blockTree, Address registry, ulong rollupId,
    ulong deployBlock, RollupXSchedule schedule, bool recheckL1AfterDerivation) : IEezFollowerRules
{
    private readonly Hash256 _rollupTopic = L1BatchScanner.RollupTopic(rollupId);

    public bool RecheckL1AfterDerivation => recheckL1AfterDerivation;

    public async ValueTask ValidateL1Reference(CancellationToken token)
    {
        RollupXL1Reference reference = schedule.L1Reference;
        EezL1Block block = await Block(reference.Number, token);
        if (block.Hash != reference.Hash || block.Timestamp != reference.Timestamp || block.MixHash != reference.PrevRandao)
        {
            throw new EezFollowerException(
                $"L1 block {reference.Number} is {block.Hash} at {block.Timestamp}, not the genesis reference {reference.Hash} at {reference.Timestamp} with its prevRandao.");
        }
    }

    public async ValueTask<Hash256?> RecoverDescendantSeed(BlockHeader endpoint, EezL1Block settling, CancellationToken token)
    {
        RollupXAnchorKind kind = schedule.AnchorKind(endpoint.Number, settling.Timestamp)
            ?? throw new EezFollowerException($"L2 block {endpoint.Number} cannot be settled in L1 block {settling.Number}.");
        if (kind == RollupXAnchorKind.Live)
        {
            return settling.ToAnchor().MixHash;
        }

        Hash256 seed = endpoint.MixHash ?? throw new EezFollowerException($"L2 block {endpoint.Number} carries no prevRandao.");
        ulong timestamp = schedule.Timestamp(endpoint.Number)!.Value;
        ulong from = schedule.L1Reference.Number;
        ulong to = settling.Number;
        while (from < to)
        {
            ulong middle = from + (to - from) / 2;
            EezL1Block block = await Block(middle, token);
            if (block.Timestamp < timestamp)
            {
                from = middle + 1;
            }
            else
            {
                to = middle;
            }
        }

        EezL1Block liveSlot = await Block(from, token);
        if (liveSlot.Timestamp == timestamp && from >= deployBlock)
        {
            List<EezL1Log> logs = await l1.GetAllLogs(registry, L1BatchScanner.L2ExecutionPerformedTopic, _rollupTopic, from, from, token);
            foreach (EezL1Log log in logs)
            {
                if (log.BlockHash != liveSlot.Hash)
                {
                    throw new L1SourceIncompleteException(from, $"L1 reorganized block {from} during seed recovery.");
                }

                if (L1BatchScanner.SettledRootOf(log) is not { } root || blockTree.FindHeader(new Hash256(root)) is not { } accepted)
                {
                    throw new L1SourceIncompleteException(from, $"The local chain does not hold an accepted endpoint from L1 block {from}; its descendant seed cannot be recovered.");
                }

                if (accepted.Number == endpoint.Number)
                {
                    seed = liveSlot.ToAnchor().MixHash;
                }
            }
        }

        if ((await Block(from, token)).Hash != liveSlot.Hash || (await Block(settling.Number, token)).Hash != settling.Hash)
        {
            throw new L1SourceIncompleteException(settling.Number, "L1 reorganized during descendant seed recovery.");
        }

        return seed;
    }

    private async Task<EezL1Block> Block(ulong number, CancellationToken token) =>
        await l1.GetBlockByNumber(number, token) ?? throw new L1SourceIncompleteException(number, $"L1 cannot serve block {number}.");
}
