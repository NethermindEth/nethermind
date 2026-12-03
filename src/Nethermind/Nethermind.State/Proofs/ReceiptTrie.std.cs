// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Proofs;

public sealed partial class ReceiptTrie
{
    public static byte[][] CalculateReceiptProofs(IReleaseSpec spec, ReadOnlySpan<TxReceipt> receipts, int index, IRlpDecoder<TxReceipt> decoder) =>
        CalculateReceiptProofs(spec, receipts, index, decoder, out _);

    /// <summary>Computes the Merkle-Patricia proof for a receipt and outputs the receipts trie root.</summary>
    /// <param name="spec">The release spec governing receipt encoding.</param>
    /// <param name="receipts">The block's receipts in transaction order.</param>
    /// <param name="index">The zero-based transaction index to prove.</param>
    /// <param name="decoder">The trie RLP decoder for receipts.</param>
    /// <param name="root">The computed receipts trie root.</param>
    /// <returns>The RLP-encoded trie nodes along the path to <paramref name="index"/>.</returns>
    public static byte[][] CalculateReceiptProofs(IReleaseSpec spec, ReadOnlySpan<TxReceipt> receipts, int index, IRlpDecoder<TxReceipt> decoder, out Hash256 root)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(decoder);
        if (receipts.IsEmpty)
        {
            root = Keccak.EmptyTreeHash;
            return [];
        }

        if (decoder is not ReceiptMessageDecoder receiptDecoder || (uint)index >= (uint)receipts.Length)
        {
            bool canBeParallel = receipts.Length > MinItemsForParallelRootHash;
            using TrackingCappedArrayPool cappedArrayPool = new(receipts.Length * 4, canBeParallel: canBeParallel);
            ReceiptTrie trie = new(spec, receipts, decoder, cappedArrayPool, canBuildProof: true, canBeParallel: canBeParallel);
            root = trie.RootHash;
            return trie.BuildProof(index);
        }

        RlpBehaviors behavior = GetBehavior(spec);
        return new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(receipts, new(receiptDecoder, behavior))
            .CalculateProof(index, out root, minItemsForParallel: IndexedTrieRoot.MinReceiptsForParallelRootHash);
    }
}
