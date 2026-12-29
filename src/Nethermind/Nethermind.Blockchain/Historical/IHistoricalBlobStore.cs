// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only


namespace Nethermind.Blockchain.Historical;

/// <summary>Stores one blob per block number.</summary>
/// <remarks>
/// A block number has a single slot, so this cannot hold the blocks of a reorg. The block hash is stored with the blob
/// and checked by every lookup.
/// </remarks>
public interface IHistoricalBlobStore : IBlockKeyedStore
{
    /// <summary>Starts writing the blob of a block, whatever is stored for its number.</summary>
    IHistoricalBlobWriter BeginWrite(ulong blockNumber);
}
