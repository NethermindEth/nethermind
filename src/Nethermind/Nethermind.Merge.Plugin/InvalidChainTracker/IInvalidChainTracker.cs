// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Merge.Plugin.InvalidChainTracker;

public interface IInvalidChainTracker : IDisposable
{
    /// <summary>
    /// Suggest that these hash are child parent of each other. Used to determine if a hash is on an invalid chain
    /// </summary>
    /// <param name="child"></param>
    /// <param name="parent"></param>
    void SetChildParent(Hash256 child, Hash256 parent);

    /// <summary>
    /// Mark the block hash as a failed block.
    /// </summary>
    /// <param name="failedBlock"></param>
    /// <param name="parent"></param>
    /// <param name="parentExecuted">
    /// Whether the parent is executed or queued for execution, so that it is the last valid hash of a block whose parent
    /// follows the merge; otherwise that last valid hash is not known.
    /// </param>
    void OnInvalidBlock(Hash256 failedBlock, Hash256? parent, bool parentExecuted = true);

    /// <summary>
    /// Determines whether a block belongs to a known invalid chain.
    /// </summary>
    /// <param name="blockHash">The block to check.</param>
    /// <param name="lastValidHash">
    /// The recorded last valid hash, or null if the block is not known to be invalid or its last valid ancestor is not known.
    /// </param>
    /// <returns>True if the block is known to be on an invalid chain; otherwise, false.</returns>
    bool IsOnKnownInvalidChain(Hash256 blockHash, out Hash256? lastValidHash);
}
