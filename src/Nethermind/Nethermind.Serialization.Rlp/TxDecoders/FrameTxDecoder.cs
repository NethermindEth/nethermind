// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp.TxDecoders;

/// <summary>Decodes the EIP-8141 frame transaction, whose EIP-2718 payload is the SSZ <c>Transaction</c> of
/// EIPs#12845 (<see cref="FrameTxSszCodec"/>).</summary>
/// <remarks>The sender is explicit, so there is no envelope signature or recovery. The payload is not self-delimiting:
/// it takes every byte left in the reader.</remarks>
public sealed class FrameTxDecoder(Func<Transaction>? transactionFactory = null)
    : BaseTxDecoder(TxType.FrameTx, transactionFactory)
{
    public override void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        transaction ??= CreateTransaction();
        FrameTxSszCodec.Read(transaction, reader.ReadRaw(reader.Remaining));
        if ((rlpBehaviors & RlpBehaviors.ExcludeHashes) == 0) transaction.Hash = FrameTxHash.Compute(transaction);
    }

    public override void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
        bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0) =>
        EncodeTransaction(transaction, ref writer, rlpBehaviors);

    public override int GetLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0) =>
        GetTransactionLength(transaction, rlpBehaviors);

    internal static void EncodeTransaction(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors)
    {
        int length = FrameTxSszCodec.GetLength(transaction);
        StartTypedTransaction(ref writer, TxType.FrameTx, length, rlpBehaviors);
        WritePayload(transaction, ref writer, length);
    }

    internal static int GetTransactionLength(Transaction transaction, RlpBehaviors rlpBehaviors) =>
        GetTypedTransactionLength(FrameTxSszCodec.GetLength(transaction), rlpBehaviors);

    /// <summary>Writes the SSZ payload, <paramref name="length"/> bytes, without a prefix.</summary>
    internal static void WritePayload(Transaction transaction, ref RlpWriter writer, int length)
    {
        using ArrayPoolSpan<byte> buffer = new(length);
        FrameTxSszCodec.Write(transaction, buffer);
        writer.WriteEncoded(buffer);
    }
}

/// <summary>
/// <see href="https://eips.ethereum.org/EIPS/eip-8250">EIP-8250</see>'s <c>nonce_calldata</c> —
/// <c>rlp(nonce_keys) || rlp(nonce_seq)</c>, the key sequence being empty on a plain-nonce transaction.
/// </summary>
/// <remarks>Shared by the payload encoder and the intrinsic-gas path, so the charge is priced off exactly the bytes
/// the wire form carries.</remarks>
public static class FrameTxNonceCalldata
{
    private static readonly RlpLimit KeysCountLimit = RlpLimit.For<Transaction>(Eip8250Constants.MaxNonceKeys, nameof(Transaction.NonceKeys));

    public static void Encode(Transaction transaction, ref RlpWriter writer)
    {
        EncodeKeys(transaction.NonceKeys ?? [], ref writer);
        writer.Encode(transaction.Nonce);
    }

    /// <summary>Writes <c>nonce_keys</c> as a list of integers.</summary>
    public static void EncodeKeys(UInt256[] nonceKeys, ref RlpWriter writer)
    {
        RlpSequence sequence = writer.StartSequence(KeysContentLength(nonceKeys));
        foreach (UInt256 nonceKey in nonceKeys)
        {
            writer.Encode(nonceKey);
        }

        writer.EndSequence(sequence);
    }

    /// <summary>Reads <c>nonce_keys</c> as a list of integers.</summary>
    /// <remarks>Not <c>DecodeArray</c>: it substitutes the default for an empty-list element, turning the wire bytes
    /// <c>c1 c0</c> into the key set <c>[0]</c> instead of rejecting them.</remarks>
    public static UInt256[] DecodeKeys(ref RlpReader reader) => DecodeKeys<OnFlag>(ref reader);

    /// <inheritdoc cref="DecodeKeys(ref RlpReader)"/>
    /// <typeparam name="TCanonicalChecks"><see cref="OnFlag"/> to check the canonical form; <see cref="OffFlag"/> to skip it, for trusted input only.</typeparam>
    [SkipLocalsInit]
    public static UInt256[] DecodeKeys<TCanonicalChecks>(ref RlpReader reader) where TCanonicalChecks : struct, IFlag
    {
        RlpReader items = reader.EnterSequence<TCanonicalChecks>(out int itemLength);
        Span<UInt256> buffer = stackalloc UInt256[Eip8250Constants.MaxNonceKeys];
        int count = 0;
        while (items.HasNext)
        {
            if (count == buffer.Length)
            {
                Rlp.GuardLimit(count + 1, items.Remaining + count + 1, KeysCountLimit);
            }

            buffer[count++] = items.DecodeUInt256<TCanonicalChecks>();
        }

        // An element may not overrun the list's declared content length: without this the under-declared
        // header c1 82 01 2c decodes as [300] just like canonical c3 82 01 2c — two hashes, one signature.
        reader.ExitSequence(in items, itemLength);

        return buffer[..count].ToArray();
    }

    /// <summary>Length in bytes of what <see cref="Encode"/> writes for <paramref name="transaction"/>.</summary>
    public static int Length(Transaction transaction) =>
        KeysLength(transaction.NonceKeys ?? [])
        + Rlp.LengthOf(transaction.Nonce);

    /// <summary>Length in bytes of what <see cref="EncodeKeys"/> writes for <paramref name="nonceKeys"/>.</summary>
    public static int KeysLength(UInt256[] nonceKeys) => Rlp.LengthOfSequence(KeysContentLength(nonceKeys));

    private static int KeysContentLength(UInt256[] nonceKeys)
    {
        int contentLength = 0;
        foreach (UInt256 nonceKey in nonceKeys)
        {
            contentLength += Rlp.LengthOf(nonceKey);
        }

        return contentLength;
    }

    /// <summary>Zero and non-zero byte counts of the priced part of what <see cref="Encode"/> writes,
    /// measured off the encoded bytes so the EIP-8141 calldata charge cannot drift from the wire form.</summary>
    /// <remarks>A non-empty key set with <see cref="Eip8250Constants.MaxNonceSeq"/> prices only the keys: the
    /// single-use sequence is encoded and signed but exempt from data pricing.</remarks>
    public static (int ZeroBytes, int NonZeroBytes) Measure(Transaction transaction)
    {
        bool isSequencePriced = transaction.NonceKeys is not { Length: > 0 } || transaction.Nonce != Eip8250Constants.MaxNonceSeq;
        int length = isSequencePriced ? Length(transaction) : KeysLength(transaction.NonceKeys!);
        // A dynamic stackalloc turns an out-of-range length into an uncatchable stack overflow, and this is
        // public: the keys can reach it from an RPC-built transaction the decoder never bounded.
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MaxCalldataLength);
        Span<byte> calldata = stackalloc byte[length];
        RlpWriter writer = RlpWriter.ContentWriter(calldata);
        if (isSequencePriced)
        {
            Encode(transaction, ref writer);
        }
        else
        {
            EncodeKeys(transaction.NonceKeys!, ref writer);
        }

        int zeros = calldata.CountZeros();
        return (zeros, length - zeros);
    }

    /// <summary>Upper bound on <c>nonce_calldata</c>: a full set of 32-byte keys (33 bytes each) behind a three-byte
    /// long-form sequence header, plus a nine-byte sequence number.</summary>
    private const int MaxCalldataLength = 3 + Eip8250Constants.MaxNonceKeys * 33 + 9;
}
