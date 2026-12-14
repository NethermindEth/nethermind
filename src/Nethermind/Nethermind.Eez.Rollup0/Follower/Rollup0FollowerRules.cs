// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Eez.Follower;

internal sealed class Rollup0FollowerRules : IEezFollowerRules
{
    internal static readonly Rollup0FollowerRules Instance = new();

    private Rollup0FollowerRules() { }

    public bool RecheckL1AfterDerivation => true;

    public void ValidateSettlement(L1SettlingBlock block, SettledHead cursor)
    {
        if (block.Roots.Length != 0 && cursor.Endpoint.Hash!.ValueHash256 != block.Roots[^1].Root)
            throw new EezFollowerException($"Rollup0 settlement in L1 block {block.Number} did not derive the last emitted root.");
    }
}
