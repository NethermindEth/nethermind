// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Evm.State;

/// <summary>A guest world state that tracks which slots the block read, so the block access list records each slot's read once.</summary>
public interface IGuestBlockReadTracker
{
    /// <summary>Marks the slot of <paramref name="storageCell"/> read in this block, loading it on first use.</summary>
    /// <returns>Whether the block had not read the slot yet, so the read goes in the block access list.</returns>
    bool MarkBlockRead(in StorageCell storageCell);

    /// <summary>Reads the slot of <paramref name="storageCell"/> as <see cref="IWorldState.Get(in StorageCell, out UInt256)"/> does, and marks it read in this block.</summary>
    /// <returns>Whether the block had not read the slot yet, so the read goes in the block access list.</returns>
    bool ReadMarkingBlockRead(in StorageCell storageCell, out UInt256 value);
}
