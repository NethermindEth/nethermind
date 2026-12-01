// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Blockchain.Receipts;

/// <summary>Receipts of several canonical blocks that are stored together when the batch is disposed.</summary>
public interface IReceiptsInsertBatch : IDisposable
{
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
}

/// <summary>
/// Optional capability on an <see cref="IReceiptsInsertBatch"/> that encodes canonical block receipts on worker
/// threads ahead of sequential batch insertion.
/// </summary>
/// <remarks>
/// <see cref="PreparedReceiptsInsert"/> holds internal storage buffers built by <see cref="PersistentReceiptStorage"/>,
/// so standalone external stores cannot construct payloads directly. External <see cref="IReceiptStorage"/> decorators
/// preserve this capability by delegating <see cref="IReceiptStorage.StartInsertBatch"/> to the wrapped storage, and
/// batch decorators can forward all three members to an inner <see cref="IPreparedReceiptsInsertBatch"/>.
/// </remarks>
public interface IPreparedReceiptsInsertBatch : IReceiptsInsertBatch
{
    /// <summary>
    /// Recovers and encodes a canonical block's decoded receipts into pooled buffers without mutating the batch.
    /// </summary>
    /// <param name="block">The block the receipts belong to.</param>
    /// <param name="receipts">The decoded receipts of <paramref name="block"/>.</param>
    /// <param name="spec">The release spec of <paramref name="block"/>.</param>
    /// <param name="prepared">The prepared payload, which must be passed to <see cref="InsertPrepared"/> or disposed.</param>
    /// <returns><see langword="true"/> when the receipts were prepared; otherwise <see langword="false"/>.</returns>
    bool TryPrepare(Block block, TxReceipt[]? receipts, IReleaseSpec spec, [NotNullWhen(true)] out PreparedReceiptsInsert? prepared);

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
        [NotNullWhen(true)] out PreparedReceiptsInsert? prepared);

    /// <summary>
    /// Adds receipts prepared by <see cref="TryPrepare"/> or <see cref="TryPrepareNetworkReceipts"/> to the batch and
    /// releases their pooled buffers.
    /// </summary>
    /// <param name="prepared">The prepared receipts to add.</param>
    /// <exception cref="ObjectDisposedException">The batch or <paramref name="prepared"/> has already been disposed or consumed.</exception>
    void InsertPrepared(PreparedReceiptsInsert prepared);
}

internal sealed class ImmediateReceiptsInsertBatch(IReceiptStorage receiptStorage) : IReceiptsInsertBatch
{
    public void Insert(Block block, TxReceipt[]? receipts) => receiptStorage.Insert(block, receipts, ensureCanonical: true);

    public bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom) =>
        receiptStorage.TryInsertNetworkReceipts(block, blockReceipts, withBloom, ensureCanonical: true);

    public void Dispose() { }
}

/// <summary>
/// Single-owner handle to pooled encoded receipt bytes and transaction hashes prepared on a worker thread for
/// <see cref="IPreparedReceiptsInsertBatch.InsertPrepared"/>.
/// </summary>
/// <remarks>
/// Created only by <see cref="PersistentReceiptStorage"/>. Buffer ownership is released at most once across
/// <see cref="Dispose"/> and <see cref="IPreparedReceiptsInsertBatch.InsertPrepared"/>.
/// </remarks>
public sealed class PreparedReceiptsInsert : IDisposable
{
    private ArrayPoolSpan<byte> _encodedRlp;
    private ArrayPoolSpan<ValueHash256> _txHashes;
    private int _released;

    internal PersistentReceiptStorage Storage { get; }
    internal BlockHeader Header { get; }
    internal Block? DecodedBlock { get; }
    internal TxReceipt[]? DecodedReceipts { get; }
    internal IReleaseSpec Spec { get; }
    internal bool IsNetworkEncoded { get; }

    internal PreparedReceiptsInsert(
        PersistentReceiptStorage storage,
        BlockHeader header,
        IReleaseSpec spec,
        ArrayPoolSpan<byte> encodedRlp,
        ArrayPoolSpan<ValueHash256> txHashes,
        bool isNetworkEncoded,
        Block? decodedBlock = null,
        TxReceipt[]? decodedReceipts = null)
    {
        Storage = storage;
        Header = header;
        Spec = spec;
        _encodedRlp = encodedRlp;
        _txHashes = txHashes;
        IsNetworkEncoded = isNetworkEncoded;
        DecodedBlock = decodedBlock;
        DecodedReceipts = decodedReceipts;
    }

    internal void ConsumeBuffers(out ArrayPoolSpan<byte> encodedRlp, out ArrayPoolSpan<ValueHash256> txHashes)
    {
        ObjectDisposedException.ThrowIf(Interlocked.Exchange(ref _released, 1) != 0, this);
        encodedRlp = _encodedRlp;
        txHashes = _txHashes;
        _encodedRlp = default;
        _txHashes = default;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            ArrayPoolSpan<byte> encodedRlp = _encodedRlp;
            ArrayPoolSpan<ValueHash256> txHashes = _txHashes;
            _encodedRlp = default;
            _txHashes = default;
            encodedRlp.Dispose();
            txHashes.Dispose();
        }
    }
}
