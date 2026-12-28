// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;

[Rlp.SkipGlobalRegistration] // Created explicitly
public sealed class ReceiptMessageDecoder69(bool skipStateAndStatus = false) : RlpDecoder<TxReceipt>
{
    protected override TxReceipt? DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        if (reader.TryReadEmptySequence())
        {
            return null;
        }

        TxReceipt txReceipt = new();

        RlpReader ctx = reader.EnterSequence(out int receiptLength);

        txReceipt.TxType = (TxType)ctx.DecodeByte();

        if (txReceipt.TxType == TxType.FrameTx)
        {
            FrameReceiptRlp.DecodePayload(ref ctx, txReceipt, rlpBehaviors);
            reader.ExitSequence(in ctx, receiptLength, rlpBehaviors);
            return txReceipt;
        }

        ReadOnlySpan<byte> firstItem = ctx.DecodeByteArraySpan();
        if (firstItem.Length is >= 1 and <= 4 && firstItem[0] == 0) ThrowNonCanonicalStatusOrGas();
        if (firstItem.Length == 1 && firstItem[0] == 1)
        {
            txReceipt.StatusCode = firstItem[0];
            txReceipt.GasUsedTotal = ctx.DecodeULong();
        }
        else if (firstItem.Length is >= 1 and <= 4)
        {
            txReceipt.GasUsedTotal = firstItem.ToULong();
        }
        else
        {
            if (firstItem.Length != 0 && firstItem.Length != Hash256.Size)
            {
                ThrowUnexpectedPostStateLength(firstItem.Length);
            }

            txReceipt.PostTransactionState = firstItem.Length == 0 ? null : new Hash256(firstItem);
            txReceipt.GasUsedTotal = ctx.DecodeULong();
        }

        RlpReader logs = ctx.EnterSequence(out int logsLength);
        txReceipt.Logs = LogEntryDecoder.DecodeLogs(ref logs, rlpBehaviors);
        ctx.ExitSequence(in logs, logsLength);

        if (ctx.HasNext && (rlpBehaviors & RlpBehaviors.AllowExtraBytes) == 0) ThrowUnexpectedReceiptField();
        reader.ExitSequence(in ctx, receiptLength, rlpBehaviors);

        return txReceipt;

        [DoesNotReturn, StackTraceHidden]
        static void ThrowUnexpectedPostStateLength(int length)
            => throw new RlpReaderException($"Unexpected post-transaction state length {length}; expected 0 or {Hash256.Size} bytes");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowNonCanonicalStatusOrGas()
            => throw new RlpReaderException("Non-canonical receipt status or gas used: leading zero byte");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowUnexpectedReceiptField()
            => throw new RlpReaderException("Unexpected receipt field");
    }

    /// <summary>The receipt's content length, and the length of the inner sequence the encoder repeats:
    /// the per-frame receipts for a frame transaction, the logs for every other type.</summary>
    private (int Total, int Inner) GetContentLength(TxReceipt? item, RlpBehaviors rlpBehaviors)
    {
        if (item is null)
        {
            return (0, 0);
        }

        if (item.TxType == TxType.FrameTx)
        {
            return (Rlp.LengthOf((byte)item.TxType) + FrameReceiptRlp.GetPayloadLength(item, out int framesLength), framesLength);
        }

        int contentLength = 0;
        contentLength += Rlp.LengthOf((byte)item.TxType);
        contentLength += Rlp.LengthOf(item.GasUsedTotal);

        int logsLength = GetLogsLength(item);
        contentLength += Rlp.LengthOfSequence(logsLength);

        bool isEip658Receipts = (rlpBehaviors & RlpBehaviors.Eip658Receipts) == RlpBehaviors.Eip658Receipts;

        if (!skipStateAndStatus)
        {
            contentLength += isEip658Receipts
                ? Rlp.LengthOf(item.StatusCode)
                : Rlp.LengthOf(item.PostTransactionState);
        }

        return (contentLength, logsLength);
    }

    private static int GetLogsLength(TxReceipt item)
    {
        int logsLength = 0;
        LogEntry[] logs = GetLogs(item);
        for (int i = 0; i < logs.Length; i++)
        {
            logsLength += Rlp.LengthOf(logs[i]);
        }

        return logsLength;
    }

    private static LogEntry[] GetLogs(TxReceipt item) =>
        item.Logs ?? throw new RlpReaderException("Receipt logs are null.");

    public override int GetLength(TxReceipt item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        (int total, _) = GetContentLength(item, rlpBehaviors);
        return Rlp.LengthOfSequence(total);
    }

    public override void Encode(ref RlpWriter writer, TxReceipt? item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        if (item is null)
        {
            writer.WriteByte(Rlp.EmptyListByte);
            return;
        }

        (int totalContentLength, int innerLength) = GetContentLength(item, rlpBehaviors);

        RlpSequence sequence = writer.StartSequence(totalContentLength);

        writer.Encode((byte)item.TxType);

        if (item.TxType == TxType.FrameTx)
        {
            FrameReceiptRlp.EncodePayload(ref writer, item, innerLength);
            writer.EndSequence(sequence);
            return;
        }

        if (!skipStateAndStatus)
        {
            if ((rlpBehaviors & RlpBehaviors.Eip658Receipts) == RlpBehaviors.Eip658Receipts)
            {
                writer.Encode(item.StatusCode);
            }
            else
            {
                writer.Encode(item.PostTransactionState);
            }
        }

        writer.Encode(item.GasUsedTotal);

        RlpSequence logsSequence = writer.StartSequence(innerLength);
        LogEntry[] logs = GetLogs(item);
        for (int i = 0; i < logs.Length; i++)
        {
            LogEntryDecoder.Instance.Encode(ref writer, logs[i]);
        }

        writer.EndSequence(logsSequence);
        writer.EndSequence(sequence);
    }
}
