// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;

namespace Nethermind.Consensus.Producers;

/// <summary>The state keys written while finalizing a local payload, for the canonical prewarmer.</summary>
internal sealed record PayloadStatePrefetch(Hash256 ParentRoot, Address[] Accounts, StorageCell[] Slots)
{
    // The retrieved payload owns the arrays. A queued or cached block must not extend their lifetime.
    private static readonly ConditionalWeakTable<Block, WeakReference<PayloadStatePrefetch>> Pending = [];

    internal void Attach(Block block, BlockHeader parent)
    {
        if (block.ParentHash == parent.Hash && parent.StateRoot == ParentRoot && block.BlockAccessListHash is null)
            Pending.AddOrUpdate(block, new(this));
    }

    internal static PayloadStatePrefetch? For(Block block, IWorldState state) =>
        Pending.TryGetValue(block, out WeakReference<PayloadStatePrefetch>? weak)
        && weak.TryGetTarget(out PayloadStatePrefetch? hints) && hints.ParentRoot == state.StateRoot ? hints : null;
}
