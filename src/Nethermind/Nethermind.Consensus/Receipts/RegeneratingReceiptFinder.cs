// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.Receipts;

/// <summary>
/// Serves receipts that are not on disk by re-executing their block, so an archive can drop stored receipt bodies
/// for any range it still holds state history for.
/// </summary>
/// <remarks>
/// Decorates the read path only. Block processing writes through <see cref="IReceiptStorage"/>, which is left
/// untouched, so nothing here can affect what gets persisted. A block with transactions but no stored receipts is
/// the signal to regenerate. If regeneration fails its root check, the query fails rather than reporting no logs.
/// </remarks>
public sealed class RegeneratingReceiptFinder(
    IReceiptFinder inner,
    IBlockFinder blockFinder,
    ReceiptsRegenerator regenerator) : IReceiptFinder
{
    private const int CacheSize = 16;
    private readonly LruCache<ValueHash256, TxReceipt[]> _regenerated = new(CacheSize, CacheSize, "regenerated receipts");

    public Hash256? FindBlockHash(Hash256 txHash) => inner.FindBlockHash(txHash);

    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => inner.Prefetch(blocks);
    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies) => inner.Prefetch(blocks, prefetchBodies);

    /// <inheritdoc/>
    /// <remarks>Serves stored receipts only; a block that needs regenerating reports <c>false</c> and goes through <see cref="Get(Block, bool, bool)"/>.</remarks>
    public bool TryGetReceipt(ReceiptRecoveryBlock block, Hash256 txHash, [NotNullWhen(true)] out TxReceipt? receipt, out int txIndex, out int logIndexStart) =>
        inner.TryGetReceipt(block, txHash, out receipt, out txIndex, out logIndexStart);

    /// <inheritdoc/>
    /// <remarks>Serves stored receipts only: regenerating them would execute the block.</remarks>
    public int FindTransactionIndex(Block block, Hash256 txHash) => inner.FindTransactionIndex(block, txHash);

    public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
    {
        TxReceipt[] stored = inner.Get(block, recover, recoverSender);
        if (stored.Length > 0) return stored;
        return TryRegenerate(block, out TxReceipt[]? regenerated) ? regenerated : Unavailable(block, stored);
    }

    public TxReceipt[] Get(Hash256 blockHash, bool recover = true)
    {
        TxReceipt[] stored = inner.Get(blockHash, recover);
        if (stored.Length > 0) return stored;
        Block? block = FindBlock(blockHash);
        return TryRegenerate(block, out TxReceipt[]? regenerated) ? regenerated : Unavailable(block, stored);
    }

    public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
    {
        // The storage answers true with an empty iterator when the body is absent, so only an iterator that has a
        // receipt proves the receipts are stored; otherwise eth_getLogs reports no logs at all for a derived block.
        bool got = inner.TryGetReceiptsIterator(blockNumber, blockHash, out iterator);
        TxReceipt[]? regenerated;
        try
        {
            if (got && !iterator.IsEmpty) return true;

            Block? found = FindBlock(blockHash);
            // The storage also answers false when it has the receipts but cannot iterate them.
            regenerated = got || found is null ? [] : inner.Get(found);
            if (regenerated.Length == 0 && !TryRegenerate(found, out regenerated))
            {
                if (found is null
                    && blockFinder.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber) is { } hdr
                    && hdr.ReceiptsRoot != Keccak.EmptyTreeHash)
                {
                    throw new ResourceNotFoundException(
                        $"Receipts for block {blockNumber} ({blockHash}) are neither stored nor reproducible because the block body is not available.");
                }
                ThrowIfUnanswerable(found);
                // No transactions, or an unknown block: the stored answer stands.
                return got;
            }
        }
        catch
        {
            // Only a successful read transfers ownership; the caller never takes it when this throws.
            if (got) iterator.Dispose();
            throw;
        }

        if (got) iterator.Dispose();
        // The obsoletion targets the storage-side callers that should stream from disk, which a regenerated block by
        // definition cannot.
#pragma warning disable 618
        iterator = new ReceiptsIterator(regenerated);
#pragma warning restore 618
        return true;
    }

    /// <summary>
    /// Reports that a block's receipts are neither stored nor reproducible, unless it has no receipts to begin with.
    /// </summary>
    /// <remarks>
    /// A caller cannot tell an empty result from an unanswerable one, so a block that does have transactions must
    /// fail loudly: silently returning no receipts reads as "no logs here" to an indexer.
    /// </remarks>
    private static TxReceipt[] Unavailable(Block? block, TxReceipt[] stored)
    {
        ThrowIfUnanswerable(block);
        return stored;
    }

    private static void ThrowIfUnanswerable(Block? block)
    {
        if (block is null || block.Transactions.Length == 0) return;
        throw new ResourceNotFoundException(
            $"Receipts for block {block.Number} ({block.Hash}) are neither stored nor reproducible from state history.");
    }

    private Block? FindBlock(Hash256 blockHash) =>
        blockFinder.FindBlock(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);

    private bool TryRegenerate(Block? block, [NotNullWhen(true)] out TxReceipt[]? receipts)
    {
        if (block is null || block.Transactions.Length == 0)
        {
            receipts = null;
            return false;
        }

        // Without this every repeated query for the same block pays another full block execution.
        if (_regenerated.TryGet(block.Hash!, out receipts)) return true;

        if (!regenerator.TryRegenerate(block, out receipts)) return false;

        _regenerated.Set(block.Hash!, receipts);
        return true;
    }
}
