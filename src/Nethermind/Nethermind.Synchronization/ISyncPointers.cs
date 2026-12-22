// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Synchronization;

public interface ISyncPointers
{
    ulong? LowestInsertedBodyNumber { get; set; }
    ulong? LowestInsertedReceiptBlockNumber { get; set; }
    ulong? LowestInsertedBlockAccessListBlockNumber { get; set; }

    /// <summary>
    /// Discards the bodies, receipts and block access list progress, so their feeds download again from the sync pivot.
    /// </summary>
    /// <remarks>
    /// The default only sets the pointers to <see langword="null"/>, which suits implementations that keep them in
    /// memory. Implementations that persist the pointers must override it to remove the persisted values, along with
    /// any completion state derived from them, before the caller writes a new sync pivot.
    /// </remarks>
    void ClearProgress()
    {
        LowestInsertedBodyNumber = null;
        LowestInsertedReceiptBlockNumber = null;
        LowestInsertedBlockAccessListBlockNumber = null;
    }
}
