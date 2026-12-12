// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class RollupXFollowerRules(IEezL1Api l1, RollupXSchedule schedule) : IEezFollowerRules
{
    public bool RecheckL1AfterDerivation => true;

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

    private async Task<EezL1Block> Block(ulong number, CancellationToken token) =>
        await l1.GetBlockByNumber(number, token) ?? throw new L1SourceIncompleteException(number, $"L1 cannot serve block {number}.");
}
