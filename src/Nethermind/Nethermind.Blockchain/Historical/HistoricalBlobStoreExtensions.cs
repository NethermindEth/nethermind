// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

public static class HistoricalBlobStoreExtensions
{
    /// <summary>Stores the blob of a block if it belongs in the store.</summary>
    /// <returns>The result of <see cref="IHistoricalBlobStore.TryBeginWrite"/>.</returns>
    public static bool TryWrite(this IHistoricalBlobStore store, ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> payload)
    {
        if (!store.TryBeginWrite(blockNumber, blockHash, out IHistoricalBlobWriter? writer)) return false;

        using (writer)
        {
            writer.Write(payload);
            writer.Commit(blockHash);
        }

        return true;
    }
}
