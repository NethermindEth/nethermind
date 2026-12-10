// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>The SSZ serialization of the EIP-8141 <c>Receipt</c> of EIPs#12845, the frame transaction receipt's
/// EIP-2718 <c>ReceiptPayload</c>.</summary>
/// <remarks>The reader accepts only canonical serializations, so a decoded receipt encodes back to the same bytes.
/// https://eips.ethereum.org/EIPS/eip-8141</remarks>
public static class FrameReceiptSszCodec
{
    private const int OffsetLength = sizeof(uint);
    private const byte Selector = 0x01;
    private const int MaxTopicsPerLog = 4;
    private const int ReceiptFixedLength = sizeof(ulong) + Address.Size + OffsetLength;
    private const int FrameReceiptFixedLength = 1 + 2 * sizeof(ulong) + OffsetLength;
    private const int LogFixedLength = Address.Size + 2 * OffsetLength;

    /// <summary>The length of the serialization of <paramref name="receipt"/>.</summary>
    /// <exception cref="RlpReaderException">The receipt is one no read path would take back.</exception>
    public static int GetLength(TxReceipt receipt)
    {
        int length = 1 + ReceiptFixedLength;
        foreach (TxFrameReceipt frameReceipt in FrameReceiptRlp.GuardEncodable(receipt))
        {
            length += OffsetLength + FrameReceiptLength(frameReceipt);
        }

        return length;
    }

    /// <summary>Serializes <paramref name="receipt"/>, a frame transaction receipt, into <paramref name="destination"/>,
    /// which is <see cref="GetLength"/> bytes long.</summary>
    /// <exception cref="RlpReaderException">The receipt is one no read path would take back.</exception>
    public static void Write(TxReceipt receipt, Span<byte> destination)
    {
        TxFrameReceipt[] frameReceipts = FrameReceiptRlp.GuardEncodable(receipt);
        destination[0] = Selector;
        Span<byte> body = destination[1..];
        BinaryPrimitives.WriteUInt64LittleEndian(body, receipt.GasUsedTotal);
        receipt.Payer!.Bytes.CopyTo(body[sizeof(ulong)..]);
        WriteOffset(body[(sizeof(ulong) + Address.Size)..], ReceiptFixedLength);

        Span<byte> frames = body[ReceiptFixedLength..];
        int position = frameReceipts.Length * OffsetLength;
        for (int i = 0; i < frameReceipts.Length; i++)
        {
            WriteOffset(frames[(i * OffsetLength)..], position);
            position += WriteFrameReceipt(frameReceipts[i], frames[position..]);
        }
    }

    /// <summary>The serialization of <paramref name="receipt"/>.</summary>
    /// <exception cref="RlpReaderException">The receipt is one no read path would take back.</exception>
    public static byte[] Write(TxReceipt receipt)
    {
        byte[] bytes = new byte[GetLength(receipt)];
        Write(receipt, bytes);
        return bytes;
    }

    /// <summary>Deserializes the frame transaction receipt <paramref name="serialization"/> into <paramref name="receipt"/>,
    /// deriving its status and logs from the frames.</summary>
    /// <exception cref="RlpReaderException">The serialization is malformed, not canonical, or past an allocation bound.</exception>
    public static void Read(TxReceipt receipt, ReadOnlySpan<byte> serialization)
    {
        if (serialization.Length < 1 + ReceiptFixedLength) ThrowMalformed("receipt is truncated");
        if (serialization[0] != Selector) ThrowMalformed("receipt selector");
        ReadOnlySpan<byte> body = serialization[1..];
        if (ReadOffset(body[(sizeof(ulong) + Address.Size)..]) != ReceiptFixedLength) ThrowMalformed("frame receipts offset");

        ReadOnlySpan<byte> frames = body[ReceiptFixedLength..];
        int count = ReadElementCount(frames, Eip8141Constants.MaxFrames, "frame receipts");
        TxFrameReceipt[] frameReceipts = new TxFrameReceipt[count];
        for (int i = 0; i < count; i++)
        {
            frameReceipts[i] = ReadFrameReceipt(Element(frames, i, count));
        }

        receipt.TxType = TxType.FrameTx;
        receipt.GasUsedTotal = BinaryPrimitives.ReadUInt64LittleEndian(body);
        receipt.Payer = new Address(body.Slice(sizeof(ulong), Address.Size));
        receipt.FrameReceipts = frameReceipts;
        FrameReceiptRlp.GuardEncodable(receipt);
        receipt.StatusCode = TxFrameReceipt.AggregateStatus(frameReceipts);
        receipt.Logs = TxFrameReceipt.ConcatLogs(frameReceipts);
    }

    private static int FrameReceiptLength(TxFrameReceipt frameReceipt)
    {
        int length = 1 + FrameReceiptFixedLength;
        foreach (LogEntry log in frameReceipt.Logs) length += OffsetLength + LogLength(log);
        return length;
    }

    private static int LogLength(LogEntry log) => LogFixedLength + log.Topics.Length * Hash256.Size + log.Data.Length;

    private static int WriteFrameReceipt(TxFrameReceipt frameReceipt, Span<byte> destination)
    {
        destination[0] = Selector;
        Span<byte> fields = destination[1..];
        fields[0] = frameReceipt.Status;
        BinaryPrimitives.WriteUInt64LittleEndian(fields[1..], frameReceipt.ExecutionGasUsed);
        BinaryPrimitives.WriteUInt64LittleEndian(fields[9..], frameReceipt.StateGasUsed);
        WriteOffset(fields[17..], FrameReceiptFixedLength);

        LogEntry[] logs = frameReceipt.Logs;
        Span<byte> logsBytes = fields[FrameReceiptFixedLength..];
        int position = logs.Length * OffsetLength;
        for (int i = 0; i < logs.Length; i++)
        {
            WriteOffset(logsBytes[(i * OffsetLength)..], position);
            position += WriteLog(logs[i], logsBytes[position..]);
        }

        return 1 + FrameReceiptFixedLength + position;
    }

    private static int WriteLog(LogEntry log, Span<byte> destination)
    {
        if (log.Topics.Length > MaxTopicsPerLog) ThrowMalformed($"log carries over {MaxTopicsPerLog} topics");
        log.Address.Bytes.CopyTo(destination);
        int topicsLength = log.Topics.Length * Hash256.Size;
        WriteOffset(destination[Address.Size..], LogFixedLength);
        WriteOffset(destination[(Address.Size + OffsetLength)..], LogFixedLength + topicsLength);
        for (int i = 0; i < log.Topics.Length; i++)
        {
            log.Topics[i].Bytes.CopyTo(destination[(LogFixedLength + i * Hash256.Size)..]);
        }

        log.Data.CopyTo(destination[(LogFixedLength + topicsLength)..]);
        return LogFixedLength + topicsLength + log.Data.Length;
    }

    private static TxFrameReceipt ReadFrameReceipt(ReadOnlySpan<byte> element)
    {
        if (element.Length < 1 + FrameReceiptFixedLength) ThrowMalformed("frame receipt is truncated");
        if (element[0] != Selector) ThrowMalformed("frame receipt selector");
        ReadOnlySpan<byte> fields = element[1..];
        if (ReadOffset(fields[17..]) != FrameReceiptFixedLength) ThrowMalformed("logs offset");

        ReadOnlySpan<byte> logsBytes = fields[FrameReceiptFixedLength..];
        int count = ReadElementCount(logsBytes, RlpLimit.ReceiptLogs.Limit, "logs");
        LogEntry[] logs = new LogEntry[count];
        for (int i = 0; i < count; i++)
        {
            logs[i] = ReadLog(Element(logsBytes, i, count));
        }

        return new TxFrameReceipt(
            fields[0],
            BinaryPrimitives.ReadUInt64LittleEndian(fields[1..]),
            BinaryPrimitives.ReadUInt64LittleEndian(fields[9..]),
            logs);
    }

    private static LogEntry ReadLog(ReadOnlySpan<byte> element)
    {
        if (element.Length < LogFixedLength) ThrowMalformed("log is truncated");
        int topicsOffset = ReadOffset(element[Address.Size..]);
        int dataOffset = ReadOffset(element[(Address.Size + OffsetLength)..]);
        if (topicsOffset != LogFixedLength || dataOffset < topicsOffset || dataOffset > element.Length) ThrowMalformed("log offsets");

        int topicsLength = dataOffset - topicsOffset;
        if (topicsLength % Hash256.Size != 0) ThrowMalformed("log topics");
        int topicCount = topicsLength / Hash256.Size;
        if (topicCount > MaxTopicsPerLog) ThrowMalformed($"log carries over {MaxTopicsPerLog} topics");

        ReadOnlySpan<byte> data = element[dataOffset..];
        if (data.Length > LogEntryDecoder.DataRlpLimit.Limit) ThrowMalformed($"log data exceeds {LogEntryDecoder.DataRlpLimit.Limit} bytes");

        Hash256[] topics = new Hash256[topicCount];
        for (int i = 0; i < topicCount; i++)
        {
            topics[i] = new Hash256(element.Slice(topicsOffset + i * Hash256.Size, Hash256.Size));
        }

        return new LogEntry(new Address(element[..Address.Size]), data.ToArray(), topics);
    }

    /// <summary>The element count of a list of variable-size elements, checking its offsets.</summary>
    private static int ReadElementCount(ReadOnlySpan<byte> bytes, int limit, string name)
    {
        if (bytes.IsEmpty) return 0;
        if (bytes.Length < OffsetLength) ThrowMalformed($"{name} offsets");
        int first = ReadOffset(bytes);
        if (first == 0 || first % OffsetLength != 0 || first > bytes.Length) ThrowMalformed($"{name} offsets");
        int count = first / OffsetLength;
        if (count > limit) ThrowMalformed($"{name} exceed {limit}");

        int previous = first;
        for (int i = 1; i < count; i++)
        {
            int offset = ReadOffset(bytes[(i * OffsetLength)..]);
            if (offset < previous || offset > bytes.Length) ThrowMalformed($"{name} offsets");
            previous = offset;
        }

        return count;
    }

    private static ReadOnlySpan<byte> Element(ReadOnlySpan<byte> bytes, int index, int count)
    {
        int start = ReadOffset(bytes[(index * OffsetLength)..]);
        int end = index + 1 == count ? bytes.Length : ReadOffset(bytes[((index + 1) * OffsetLength)..]);
        return bytes[start..end];
    }

    private static int ReadOffset(ReadOnlySpan<byte> bytes)
    {
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (offset > int.MaxValue) ThrowMalformed("offset");
        return (int)offset;
    }

    private static void WriteOffset(Span<byte> destination, int offset) => BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)offset);

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowMalformed(string what) =>
        throw new RlpReaderException($"Invalid {nameof(TxType.FrameTx)} receipt SSZ encoding: {what}");
}
