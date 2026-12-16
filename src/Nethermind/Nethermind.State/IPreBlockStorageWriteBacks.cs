// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.State;

/// <summary>
/// Resolves a read of a slot whose pre-block storage an earlier transaction of the block wiped by a contract creation.
/// </summary>
/// <remarks>
/// The creating transaction can write the slot back to its pre-block value, which the block access list shows only as
/// a read. Only that transaction's execution knows the value, so a later transaction that reads the slot depends on it.
/// </remarks>
internal interface IPreBlockStorageWriteBacks
{
    /// <summary>Sets <paramref name="value"/> to the slot's write-back, if any, once the creating transaction has run.</summary>
    /// <param name="cell">The slot read.</param>
    /// <param name="readerIndex">The block access index of the reading transaction.</param>
    /// <param name="value">The wiped value, zero, which a write-back replaces.</param>
    void Resolve(in StorageCell cell, uint readerIndex, ref UInt256 value);
}
