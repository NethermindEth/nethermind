// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Blockchain.Receipts;

/// <summary>Receipts of several canonical blocks that are stored together when the batch is disposed.</summary>
public interface IReceiptsInsertBatch : IDisposable
{
    /// <summary>Whether this batch can encode receipts on worker threads ahead of <see cref="InsertPrepared"/>.</summary>
    bool CanPrepare => false;

    /// <summary>Adds the receipts of a canonical block to the batch.</summary>
    void Insert(Block block, TxReceipt[]? receipts);

    /// <summary>
    /// Adds the receipts of a canonical block to the batch in their network encoding, without decoding them.
    /// </summary>
    /// <param name="block">The block, with the transactions the receipts belong to. Read it only during the call: the
    /// caller may return its transactions to the pool as soon as the call returns.</param>
    /// <param name="blockReceipts">The RLP list of the block's receipts as a peer sends it in a receipts message.</param>
    /// <param name="withBloom"><see langword="true"/> when each receipt carries its bloom (eth/63 to eth/68);
    /// <see langword="false"/> when the blooms are left out (eth/69 and later).</param>
    /// <returns><see langword="false"/> when the store does not take encoded receipts and adds nothing; the caller then
    /// decodes the receipts and adds them with <see cref="Insert"/>.</returns>
    bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom);

    /// <summary>
    /// Recovers and encodes a canonical block's decoded receipts into pooled buffers without mutating the batch.
    /// </summary>
    /// <param name="block">The block the receipts belong to.</param>
    /// <param name="receipts">The decoded receipts of <paramref name="block"/>.</param>
    /// <param name="spec">The release spec of <paramref name="block"/>.</param>
    /// <param name="prepared">The prepared payload, which must be passed to <see cref="InsertPrepared"/> or disposed.</param>
    /// <returns><see langword="true"/> when the receipts were prepared; otherwise <see langword="false"/>.</returns>
    bool TryPrepare(Block block, TxReceipt[]? receipts, IReleaseSpec spec, out PreparedReceiptsInsert prepared)
    {
        prepared = default;
        return false;
    }

    /// <summary>
    /// Encodes a canonical block's network receipts and hashes its RLP-encoded transactions into pooled buffers without
    /// mutating the batch.
    /// </summary>
    /// <param name="header">The block header.</param>
    /// <param name="blockRlp">The RLP-encoded block containing the transactions.</param>
    /// <param name="blockReceipts">The RLP list of the block's receipts as a peer sends it in a receipts message.</param>
    /// <param name="withBloom"><see langword="true"/> when each receipt carries its bloom (eth/63 to eth/68);
    /// <see langword="false"/> when the blooms are left out (eth/69 and later).</param>
    /// <param name="spec">The release spec of <paramref name="header"/>.</param>
    /// <param name="prepared">The prepared payload, which must be passed to <see cref="InsertPrepared"/> or disposed.</param>
    /// <returns><see langword="true"/> when the store takes encoded receipts and prepared them; otherwise <see langword="false"/>.</returns>
    bool TryPrepareNetworkReceipts(
        BlockHeader header,
        ReadOnlyMemory<byte> blockRlp,
        ReadOnlyMemory<byte> blockReceipts,
        bool withBloom,
        IReleaseSpec spec,
        out PreparedReceiptsInsert prepared)
    {
        prepared = default;
        return false;
    }

    /// <summary>
    /// Adds receipts prepared by <see cref="TryPrepare"/> or <see cref="TryPrepareNetworkReceipts"/> to the batch and
    /// releases their pooled buffers.
    /// </summary>
    /// <param name="prepared">The prepared receipts to add.</param>
    void InsertPrepared(ref PreparedReceiptsInsert prepared) => prepared.Dispose();
}

internal sealed class ImmediateReceiptsInsertBatch(IReceiptStorage receiptStorage) : IReceiptsInsertBatch
{
    public void Insert(Block block, TxReceipt[]? receipts) => receiptStorage.Insert(block, receipts, ensureCanonical: true);

    public bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom) =>
        receiptStorage.TryInsertNetworkReceipts(block, blockReceipts, withBloom, ensureCanonical: true);

    public void Dispose() { }
}

/// <summary>Holds pooled encoded receipt bytes and transaction hashes prepared on a worker thread for <see cref="IReceiptsInsertBatch.InsertPrepared"/>.</summary>
public struct PreparedReceiptsInsert : IDisposable
{
    internal BlockHeader? Header;
    internal Block? DecodedBlock;
    internal TxReceipt[]? DecodedReceipts;
    internal IReleaseSpec? Spec;
    internal ArrayPoolSpan<byte> EncodedRlp;
    internal ArrayPoolSpan<ValueHash256> TxHashes;
    internal bool HasEncodedRlp;
    internal bool HasTxHashes;
    internal bool IsNetworkEncoded;

    /// <inheritdoc/>
    public void Dispose()
    {
        if (HasEncodedRlp)
        {
            HasEncodedRlp = false;
            EncodedRlp.Dispose();
        }

        if (HasTxHashes)
        {
            HasTxHashes = false;
            TxHashes.Dispose();
        }
    }
}
