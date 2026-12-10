// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>The values the transaction and receipt tries hold for a frame transaction: <c>FRAME_TX_TYPE || hash_tree_root</c>
/// of the SSZ <c>Transaction</c> or <c>Receipt</c> of EIPs#12845, in place of the type byte and the EIP-2718 payload.</summary>
/// <remarks>https://eips.ethereum.org/EIPS/eip-8141</remarks>
public static class FrameTrieValue
{
    /// <summary>The transaction trie value of <paramref name="transaction"/>, a frame transaction.</summary>
    public static byte[] Of(Transaction transaction) =>
        FrameTxSsz<Sha256SszTreeHasher>.TrieValue(FrameTxSsz<Sha256SszTreeHasher>.TxRoot(transaction));

    /// <summary>The receipt trie value of <paramref name="receipt"/>, a frame transaction receipt.</summary>
    public static byte[] Of(TxReceipt receipt) =>
        FrameTxSsz<Sha256SszTreeHasher>.TrieValue(FrameTxSsz<Sha256SszTreeHasher>.ReceiptRoot(receipt));

    /// <summary>Whether <paramref name="typedEncoding"/> is the EIP-2718 encoding of a frame transaction.</summary>
    public static bool IsFrameTx(ReadOnlySpan<byte> typedEncoding) =>
        !typedEncoding.IsEmpty && typedEncoding[0] == (byte)TxType.FrameTx;

    /// <summary>The transaction trie value of the frame transaction whose EIP-2718 encoding is <paramref name="typedEncoding"/>.</summary>
    public static byte[] OfTypedEncoding(ReadOnlySpan<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);
        byte[] trieValue = Of(transaction!);
        TxDecoder.TxObjectPool.Return(transaction!);
        return trieValue;
    }
}
