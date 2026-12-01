// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Follower;

/// <summary>Profile rules for establishing and recovering the follower's L1 settlement cursor.</summary>
public interface IEezFollowerRules
{
    /// <summary>Whether to recheck the L1 block after deriving its settlements.</summary>
    bool RecheckL1AfterDerivation { get; }

    /// <summary>Checks that L1 matches the profile's genesis reference, if present.</summary>
    ValueTask ValidateL1Reference(CancellationToken token) => ValueTask.CompletedTask;

    /// <summary>Checks the derived endpoint before the follower publishes it as safe.</summary>
    void ValidateSettlement(L1SettlingBlock block, SettledHead cursor) { }

    /// <summary>Recovers the derivation seed for the next settled block, when the profile uses one.</summary>
    ValueTask<Hash256?> RecoverDescendantSeed(BlockHeader endpoint, EezL1Block settling, CancellationToken token) => default;
}
