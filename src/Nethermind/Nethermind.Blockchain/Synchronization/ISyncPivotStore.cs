// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Synchronization;

/// <summary>Holds and persists the sync pivot.</summary>
/// <remarks>Separate from <see cref="IBlockTree"/> so that the stores the block tree reads can depend on the pivot too.</remarks>
public interface ISyncPivotStore
{
    /// <inheritdoc cref="IBlockTree.SyncPivot"/>
    (ulong BlockNumber, Hash256? BlockHash) SyncPivot { get; set; }

    /// <inheritdoc cref="IBlockTree.StoredPivotDisabledUpdater"/>
    bool StoredPivotDisabledUpdater { get; }

    /// <summary>Replaces the pivot, and in the same write clears the lowest inserted header and records the replaced pivot.</summary>
    void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot);

    /// <summary>Raised after the pivot changed to another block.</summary>
    /// <remarks>Raised on the thread that sets the pivot, which can be in the middle of a main chain update, so a handler must return quickly.</remarks>
    event EventHandler<SyncPivotChangedEventArgs>? SyncPivotChanged;
}
