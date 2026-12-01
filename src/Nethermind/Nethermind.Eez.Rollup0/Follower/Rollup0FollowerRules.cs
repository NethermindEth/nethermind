// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Eez.Follower;

internal sealed class Rollup0FollowerRules : IEezFollowerRules
{
    internal static readonly Rollup0FollowerRules Legacy = new(false);
    internal static readonly Rollup0FollowerRules Native = new(true);

    private Rollup0FollowerRules(bool native) => RecheckL1AfterDerivation = native;

    public bool RecheckL1AfterDerivation { get; }

    public void ValidateSettlement(L1SettlingBlock block, SettledHead cursor)
    {
        if (RecheckL1AfterDerivation && block.Roots.Length != 0 &&
            cursor.Endpoint.Hash!.ValueHash256 != block.Roots[^1].Root)
            throw new EezFollowerException($"Rollup0 settlement in L1 block {block.Number} did not derive the last emitted root.");
    }
}
