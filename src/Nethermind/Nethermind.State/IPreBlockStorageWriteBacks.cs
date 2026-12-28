// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.State;

/// <summary>
/// Resolves a read of a slot whose pre-block storage an earlier transaction of the block wiped by a contract creation.
/// </summary>
/// <remarks>
/// Only the execution of the earlier transaction shows whether it wiped the storage, and the creating transaction can
/// write the slot back to its pre-block value, which the block access list shows only as a read. A later transaction
/// that reads the slot depends on that execution.
/// </remarks>
internal interface IPreBlockStorageWriteBacks
{
    /// <summary>Reads the slot as a creation at an earlier index left it, once that creation has run.</summary>
    /// <param name="cell">The slot read.</param>
    /// <param name="readerIndex">The block access index of the reading transaction.</param>
    /// <param name="value">The slot's write-back, or zero for a wiped slot.</param>
    /// <returns>Whether an earlier index removed the storage; if not, the slot keeps its pre-block value.</returns>
    bool TryResolve(in StorageCell cell, uint readerIndex, out UInt256 value);

    /// <summary>
    /// Whether an earlier index removed <paramref name="address"/>, for the transaction at <paramref name="readerIndex"/>
    /// that changes the empty account first.
    /// </summary>
    bool IsRemovedBefore(Address address, uint readerIndex);
}
