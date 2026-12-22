// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Int256;

namespace Nethermind.EraE.Store;

public interface IEraStore : IDisposable
{
    Task<(Block?, TxReceipt[]?)> FindBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default);

    /// <summary>Finds a block, its body as stored in the archive, its receipts, and its total difficulty when the archive records one.</summary>
    /// <remarks>The body lets a block be stored as read, without encoding it again. Dispose the body when done.</remarks>
    Task<(Block?, ArrayPoolList<byte>?, TxReceipt[]?, UInt256?)> FindEncodedBlockAndReceipts(ulong number, bool ensureValidated = true, CancellationToken cancellation = default);
    (ulong First, ulong Last) BlockRange { get; }

    bool HasEpoch(ulong blockNumber);

    /// Used for alignment when parallelizing imports so different tasks work on different files.
    ulong NextEraStart(ulong blockNumber);
}
