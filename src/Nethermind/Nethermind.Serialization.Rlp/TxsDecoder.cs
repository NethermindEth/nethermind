// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Decodes a list of EIP-2718 <c>TransactionType || TransactionPayload</c> entries.</summary>
/// <remarks>Transaction objects are freshly allocated because payloads and inclusion lists retain them.</remarks>
public static partial class TxsDecoder
{
    private const int ParallelDecodeThreshold = 32;

    /// <param name="skipErrors">
    /// When set, undecodable entries are dropped and the result is compacted, so the returned array can be
    /// shorter than <paramref name="txData"/> and never carries an error. Otherwise the first bad entry
    /// fails the whole call.
    /// </param>
    /// <remarks>Copies calldata and delayed-hash bytes so decoded transactions do not borrow the input.
    /// Long lists decode in parallel. A failure the parallel pass does not skip falls back to the serial pass, so the
    /// reported error is always the one a single-threaded decode would have produced.</remarks>
    public static TransactionDecodingResult DecodeTxs(byte[][] txData, bool skipErrors) => DecodeTxs(txData, skipErrors, borrowMemory: false);

    /// <summary>Decodes transactions borrowing the input buffers.</summary>
    /// <remarks>Calldata and delayed-hash bytes alias the caller's arrays, which must remain unmodified
    /// for the lifetime of the decoded transactions. Use <see cref="DecodeTxs(byte[][], bool)"/> when copying is required.</remarks>
    internal static TransactionDecodingResult DecodeTxsBorrowingBuffers(byte[][] txData, bool skipErrors) => DecodeTxs(txData, skipErrors, borrowMemory: true);

    private static TransactionDecodingResult DecodeTxs(byte[][] txData, bool skipErrors, bool borrowMemory)
    {
        IRlpDecoder<Transaction>? rlpDecoder = Rlp.GetDecoder<Transaction>();
        if (rlpDecoder is null) return new TransactionDecodingResult($"{nameof(Transaction)} decoder is not registered");

        return txData.Length < ParallelDecodeThreshold
            ? DecodeSequential(txData, rlpDecoder, skipErrors, borrowMemory)
            : DecodeParallel(txData, rlpDecoder, skipErrors, borrowMemory);
    }

    /// <summary>Checks that every entry decodes as a transaction.</summary>
    /// <remarks>Decodes one entry at a time and keeps no decoded transaction, so a rejected payload does not
    /// allocate an array sized by its entry count. Stops at the first entry that does not decode.</remarks>
    internal static bool AreDecodable(byte[][] txData)
    {
        IRlpDecoder<Transaction>? rlpDecoder = Rlp.GetDecoder<Transaction>();
        if (rlpDecoder is null) return false;

        foreach (byte[] rlp in txData)
        {
            try
            {
                DecodeTransaction(rlpDecoder, rlp, borrowMemory: true);
            }
            catch (Exception e) when (e is RlpReaderException or ArgumentException)
            {
                return false;
            }
        }

        return true;
    }

    private static Transaction DecodeTransaction(IRlpDecoder<Transaction> rlpDecoder, byte[] rlp, bool borrowMemory)
    {
        RlpReader ctx = new(rlp);
        RlpBehaviors behaviors = RlpBehaviors.SkipTypedWrapping | RlpBehaviors.SkipPooledTransactions;
        if (!borrowMemory || rlpDecoder is not TxDecoder txDecoder)
        {
            return rlpDecoder.DecodeCompleteNotNull(ref ctx, behaviors);
        }

        Transaction? transaction = null;
        txDecoder.Decode(ref ctx, ref transaction, behaviors, rlp);
        ctx.CheckEnd();
        return transaction ?? throw new RlpReaderException($"{nameof(Transaction)} decoding returned null");
    }

    private static TransactionDecodingResult DecodeSequential(byte[][] txData, IRlpDecoder<Transaction> rlpDecoder, bool skipErrors, bool borrowMemory)
    {
        Transaction[] transactions = new Transaction[txData.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            try
            {
                transactions[i] = DecodeTransaction(rlpDecoder, txData[i], borrowMemory);
            }
            catch (RlpReaderException e)
            {
                if (!skipErrors) return new TransactionDecodingResult($"Transaction {i} is not valid: {e.Message}");
            }
            catch (ArgumentException)
            {
                if (!skipErrors) return new TransactionDecodingResult($"Transaction {i} is not valid");
            }
        }

        return Complete(transactions, txData, skipErrors, borrowMemory);
    }

    private static TransactionDecodingResult Complete(Transaction[] decoded, byte[][] wire, bool skipErrors, bool borrowMemory)
    {
        byte[][]? encodings = borrowMemory ? wire : null;
        int firstMissing = skipErrors ? Array.IndexOf(decoded, null) : -1;
        if (firstMissing >= 0)
        {
            int count = firstMissing;
            for (int i = firstMissing + 1; i < decoded.Length; i++)
                if (decoded[i] is not null) count++;

            if (borrowMemory)
            {
                encodings = new byte[count][];
                wire.AsSpan(0, firstMissing).CopyTo(encodings);
            }
            int next = firstMissing;
            for (int i = firstMissing + 1; i < decoded.Length; i++)
            {
                if (decoded[i] is null) continue;
                decoded[next] = decoded[i];
                if (encodings is not null) encodings[next] = wire[i];
                next++;
            }
            Array.Resize(ref decoded, count);
        }
        return new TransactionDecodingResult(decoded, encodings);
    }
}

/// <summary>Outcome of <see cref="TxsDecoder.DecodeTxs"/>: <see cref="Error"/> is non-null exactly when
/// decoding failed, and <see cref="Transactions"/> is empty in that case.</summary>
public readonly struct TransactionDecodingResult
{
    internal readonly byte[][]? Encodings;

    internal TransactionDecodingResult(Transaction[] transactions, byte[][]? encodings) : this(transactions) => Encodings = encodings;

    public readonly string? Error;
    public readonly Transaction[] Transactions = [];

    public TransactionDecodingResult(Transaction[] transactions) => Transactions = transactions;

    public TransactionDecodingResult(string error) => Error = error;
}
