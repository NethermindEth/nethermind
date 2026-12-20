// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Xdc.Spec;
using System;

namespace Nethermind.Xdc;

/// <summary>The protector and observer reward tiers of a standby pool, and the standby nodes left after them.</summary>
public readonly record struct StandbyRewardTiers(ArraySegment<Address> Protectors, ArraySegment<Address> Observers, ArraySegment<Address> Standby)
{
    /// <summary>Splits a standby pool into the reward tiers capped by <paramref name="spec"/>.</summary>
    /// <remarks>The pool is stake-descending, so each tier is the next leading slice of it, as in XDPoSChain's <c>splitStandbyPool</c>.</remarks>
    public static StandbyRewardTiers Split(Address[] standbyPool, IXdcReleaseSpec spec)
    {
        int protectorEnd = Math.Min(spec.MaxProtectorNodes, standbyPool.Length);
        int observerEnd = (int)Math.Min((long)protectorEnd + spec.MaxObserverNodes, standbyPool.Length);
        ArraySegment<Address> pool = standbyPool;
        return new(pool[..protectorEnd], pool[protectorEnd..observerEnd], pool[observerEnd..]);
    }
}
