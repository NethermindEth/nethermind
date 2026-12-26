// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.FastBlocks;

/// <summary>A feed that downloads old block data from the sync pivot down to a barrier.</summary>
public interface IBarrierSyncFeed<T> : ISimpleSyncFeed<T> where T : class
{
    /// <summary>Whether there is nothing to download at the moment.</summary>
    bool IsFinished { get; }

    /// <summary>Sets the range to download from the current sync pivot. Must be called before the first request.</summary>
    void InitializeFeed();
}
