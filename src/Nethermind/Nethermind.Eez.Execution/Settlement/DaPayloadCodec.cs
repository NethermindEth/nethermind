// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The EEZ message stream carried in <c>batch.callData</c> (no blobs yet, so the calldata is the whole stream):
/// the protocol version, one <c>ChainOperation</c> whose opaque operations are the rollup's
/// <c>native_block_span_v0</c>, then one <c>Initiate</c>, (<c>Call</c>, <c>Return</c>)+, <c>Finish</c> bracket per
/// outbound transaction or inbound call. Stream scalars are little-endian and its <c>bytes</c> lengths are varints that may be padded; span
/// varints must be minimal and span runs maximal, so a span has exactly one encoding.
/// </summary>
public static class DaPayloadCodec
{
    public const byte StreamVersion = 0x00;
    public const byte SpanVersion = 0x00;
    public const int MaxExtraData = 32;

    /// <exception cref="EezSettlementException">The stream or its span is malformed.</exception>
    public static DaPayload Decode(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0) throw Invalid("the payload is empty");

        DaReader reader = new(payload);

        if (reader.Byte("stream version") != StreamVersion) throw Invalid("unsupported stream version");

        reader.Expect(NativeStream.ChainOperation);
        ulong rollupId = reader.UInt64("chain id");
        DaSpan span = DecodeSpan(reader.Bytes("operations", padded: true));

        List<DaAction[]> brackets = [];
        while (reader.Remaining != 0) brackets.Add(DecodeBracket(ref reader));

        return new DaPayload(rollupId, span, brackets.ToArray());
    }

    /// <exception cref="EezSettlementException">
    /// The span is empty, a field exceeds its limit, or a bracket holds no call or calls from different rollups.
    /// </exception>
    public static byte[] Encode(ulong rollupId, IReadOnlyList<DaBlock> blocks,
        IReadOnlyList<IReadOnlyList<DaAction>> brackets)
    {
        List<byte> stream = [StreamVersion, NativeStream.ChainOperation];
        DaWriter.UInt64(stream, rollupId);
        DaWriter.Bytes(stream, EncodeSpan(blocks).ToArray());
        foreach (IReadOnlyList<DaAction> bracket in brackets)
        {
            EnsureOneSource(bracket);
            NativeStream.EncodeMessage(stream, new StreamMessage.Initiate(bracket[0].SourceRollupId, default));
            foreach (DaAction action in bracket)
            {
                if (action.IsStatic)
                {
                    if (!action.Value.IsZero) throw Invalid("a static call cannot carry value");
                    NativeStream.EncodeMessage(stream, new StreamMessage.StaticCall(action.TargetRollupId, action.SourceAddress, action.TargetAddress,
                        action.Gas, action.Data));
                }
                else
                {
                    NativeStream.EncodeMessage(stream, new StreamMessage.Call(action.TargetRollupId, action.SourceAddress, action.TargetAddress,
                        action.Value, action.Gas, action.Data));
                }
                NativeStream.EncodeMessage(stream, new StreamMessage.Return(action.Success, action.ReturnData));
            }

            NativeStream.EncodeMessage(stream, new StreamMessage.Finish());
        }

        return stream.ToArray();
    }

    /// <remarks>A <c>Call</c> never encodes its source: the bracket's <c>Initiate</c> names it for every sibling.</remarks>
    private static void EnsureOneSource(IReadOnlyList<DaAction> bracket)
    {
        if (bracket.Count == 0) throw InvalidBracket();

        for (int i = 1; i < bracket.Count; i++)
        {
            if (bracket[i].SourceRollupId != bracket[0].SourceRollupId) throw InvalidBracket();
        }

        static EezSettlementException InvalidBracket() => Invalid("an action bracket must hold at least one call, all from its initiating rollup");
    }

    private static DaAction[] DecodeBracket(ref DaReader reader)
    {
        reader.Expect(NativeStream.Initiate);
        ulong sourceRollupId = reader.UInt64("initiate chain id");
        if (!reader.Bytes("tx data", padded: true).IsEmpty)
        {
            throw Invalid("the initiating tx data is not empty");
        }

        byte kind = reader.Byte("message type");
        List<DaAction> bracket = [];
        while (kind is NativeStream.Call or NativeStream.StaticCall)
        {
            bracket.Add(DecodeCall(ref reader, sourceRollupId, kind == NativeStream.StaticCall));
            kind = reader.Byte("message type");
        }
        if (bracket.Count == 0) throw Invalid($"expected message type {NativeStream.Call} or {NativeStream.StaticCall} to open the action bracket");
        if (kind != NativeStream.Finish) throw Invalid($"expected message type {NativeStream.Finish}");
        return bracket.ToArray();
    }

    private static DaAction DecodeCall(ref DaReader reader, ulong sourceRollupId, bool isStatic)
    {
        ulong targetRollupId = reader.UInt64("to chain");
        Address sourceAddress = new(reader.Take("from address", Address.Size).ToArray());
        Address targetAddress = new(reader.Take("to address", Address.Size).ToArray());
        UInt256 value = isStatic ? UInt256.Zero : new(reader.Take("value", 32).Span, isBigEndian: false);
        ulong gas = reader.UInt64("gas");
        byte[] data = reader.Bytes("data", padded: true).ToArray();
        bool success = reader.Byte("return message") switch
        {
            NativeStream.ReturnSuccess => true,
            NativeStream.ReturnFail => false,
            byte other => throw Invalid($"unknown message type {other}"),
        };
        byte[] returnData = reader.Bytes("return data", padded: true).ToArray();
        return new DaAction(sourceRollupId, targetRollupId, sourceAddress, targetAddress, value, gas, data, success, returnData, isStatic);
    }

    private static DaSpan DecodeSpan(ReadOnlyMemory<byte> operations)
    {
        DaReader reader = new(operations);
        if (operations.Length == 0 || reader.Byte("span version") != SpanVersion)
        {
            throw Invalid("unsupported span version");
        }

        int blockCount = reader.Varint("block count", padded: false);
        if (blockCount == 0) throw Invalid("the span has no blocks");

        reader.EnsurePlausible("block count", blockCount, 1);
        int[] counts = new int[blockCount];
        long totalTransactions = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] = reader.Varint("transaction count", padded: false);
            totalTransactions += counts[i];
        }

        Address[] beneficiaries = DecodeRuns(ref reader, blockCount, "beneficiary", static (ref DaReader r) => new Address(r.Take("beneficiary", Address.Size).ToArray()));
        ReadOnlyMemory<byte>[] extraData = DecodeRuns(ref reader, blockCount, "extra data", static (ref DaReader r) =>
        {
            int length = r.Byte("extra data length");
            return length > MaxExtraData ? throw Invalid($"extra data length {length} exceeds {MaxExtraData}") : r.Take("extra data", length);
        });

        reader.EnsurePlausible("transaction count", totalTransactions, 2);
        int[] lengths = new int[totalTransactions];
        long totalBytes = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            lengths[i] = reader.Varint("transaction length", padded: false);
            if (lengths[i] == 0) throw Invalid($"transaction {i} is empty");

            totalBytes += lengths[i];
        }

        if (totalBytes != reader.Remaining)
        {
            throw Invalid($"the transactions declare {totalBytes} bytes, but {reader.Remaining} remain");
        }

        ReadOnlyMemory<byte>[] transactions = new ReadOnlyMemory<byte>[lengths.Length];
        for (int i = 0; i < transactions.Length; i++) transactions[i] = reader.Take("transaction", lengths[i]);

        return new DaSpan(counts, beneficiaries, extraData, transactions);
    }

    private delegate T ReadValue<out T>(ref DaReader reader);

    private static T[] DecodeRuns<T>(ref DaReader reader, int blockCount, string field, ReadValue<T> read)
    {
        T[] values = new T[blockCount];
        int filled = 0;
        bool hasPrevious = false;
        T previous = default!;
        while (filled < blockCount)
        {
            int runLength = reader.Varint(field, padded: false);
            if (runLength == 0) throw Invalid($"a {field} run is empty");

            T value = read(ref reader);
            if (hasPrevious && RunValuesEqual(previous, value)) throw Invalid($"adjacent {field} runs repeat a value");

            if ((long)filled + runLength > blockCount) throw Invalid($"{field} runs cover more than the span's blocks");

            values.AsSpan(filled, runLength).Fill(value);
            filled += runLength;
            previous = value;
            hasPrevious = true;
        }

        return values;
    }

    private static bool RunValuesEqual<T>(T left, T right) => (left, right) switch
    {
        (ReadOnlyMemory<byte> a, ReadOnlyMemory<byte> b) => a.Span.SequenceEqual(b.Span),
        _ => EqualityComparer<T>.Default.Equals(left, right),
    };

    private static List<byte> EncodeSpan(IReadOnlyList<DaBlock> blocks)
    {
        if (blocks.Count == 0) throw Invalid("the span has no blocks");

        List<byte> span = [SpanVersion];
        DaWriter.Varint(span, (uint)blocks.Count);
        foreach (DaBlock block in blocks) DaWriter.Varint(span, (uint)block.Transactions.Count);

        for (int start = 0; start < blocks.Count;)
        {
            int end = start + 1;
            while (end < blocks.Count && blocks[end].Beneficiary == blocks[start].Beneficiary) end++;

            DaWriter.Varint(span, (uint)(end - start));
            span.AddRange(blocks[start].Beneficiary.Bytes);
            start = end;
        }

        for (int start = 0; start < blocks.Count;)
        {
            byte[] extraData = blocks[start].ExtraData;
            if (extraData.Length > MaxExtraData)
            {
                throw Invalid($"extra data length {extraData.Length} exceeds {MaxExtraData}");
            }

            int end = start + 1;
            while (end < blocks.Count && blocks[end].ExtraData.AsSpan().SequenceEqual(extraData)) end++;

            DaWriter.Varint(span, (uint)(end - start));
            span.Add((byte)extraData.Length);
            span.AddRange(extraData);
            start = end;
        }

        foreach (DaBlock block in blocks)
        {
            foreach (byte[] transaction in block.Transactions) DaWriter.Varint(span, (uint)transaction.Length);
        }

        foreach (DaBlock block in blocks)
        {
            foreach (byte[] transaction in block.Transactions) span.AddRange(transaction);
        }

        return span;
    }

    private static EezSettlementException Invalid(string reason) => DaReader.Invalid(reason);
}

/// <summary>
/// The L2 blocks a batch settles, as its DA carries them: per block the beneficiary, the extra data and the
/// transactions that are not derived from L1. Transactions are kept in block-major order.
/// </summary>
public sealed record DaSpan(int[] TransactionCounts, Address[] Beneficiaries, ReadOnlyMemory<byte>[] ExtraData, ReadOnlyMemory<byte>[] Transactions)
{
    public int BlockCount => TransactionCounts.Length;
}

/// <summary>One block as a composer publishes it: its beneficiary, its extra data and its transactions not derived from L1.</summary>
public readonly record struct DaBlock(Address Beneficiary, byte[] ExtraData, IReadOnlyList<byte[]> Transactions);

/// <summary>
/// The DA stream of one batch: the rollup it belongs to, its block span and one action bracket per effect entry. An
/// outbound bracket holds one action per call of its entry, in call order; an inbound bracket holds its one delivery.
/// </summary>
public sealed record DaPayload(ulong RollupId, DaSpan Span, DaAction[][] Actions);

/// <summary>
/// One cross-chain call as the DA stream publishes it: a <c>Call</c> and its <c>Return</c> inside an <c>Initiate</c> …
/// <c>Finish</c> bracket.
/// </summary>
public sealed record DaAction(
    ulong SourceRollupId,
    ulong TargetRollupId,
    Address SourceAddress,
    Address TargetAddress,
    UInt256 Value,
    ulong Gas,
    byte[] Data,
    bool Success,
    byte[] ReturnData,
    bool IsStatic = false)
{
    /// <summary>The entry the action stands for, rebuilt the way derivation rebuilds it.</summary>
    public ExecutionEntry ToEntry(ulong rollupId)
    {
        bool outbound = SourceRollupId == rollupId && TargetRollupId == EezConstants.L1RollupId;
        bool inbound = TargetRollupId == rollupId;
        if (!outbound && !inbound)
        {
            throw new EezSettlementException($"DA action from rollup {SourceRollupId} to rollup {TargetRollupId} does not involve rollup {rollupId}.");
        }

        if (IsStatic && (!outbound || !Value.IsZero || !Success))
            throw new EezSettlementException("A static DA action must be a successful, zero-value outbound call.");

        CrossChainCall call = new(0, IsStatic, Gas, SourceAddress, SourceRollupId, TargetAddress, Value, Data);
        if (outbound) return new ExecutionEntry([], default, [call], [], default, rollupId, Success, ReturnData);

        ValueHash256 callHash = CrossChainCallHash.Compute(false, SourceAddress, SourceRollupId, TargetAddress, TargetRollupId, Value, 0, Data);
        ValueHash256 rollingHash = RollingHash.SingleL2Call(callHash, Success, ReturnData);
        return new ExecutionEntry([], callHash, [call], [], rollingHash, rollupId, Success, ReturnData);
    }

    /// <summary>The action that publishes <paramref name="entry"/>, the inverse of <see cref="ToEntry"/>.</summary>
    public static DaAction FromEntry(ExecutionEntry entry, ulong rollupId)
    {
        if (entry.Calls is not [{ } call])
        {
            throw new EezSettlementException("A DA action needs exactly one call on its entry.");
        }

        if (entry.ExpectedCalls.Length != 0 || call.RevertNextNCalls != 0)
        {
            throw new EezSettlementException("A DA action needs a flat call without expected calls.");
        }

        if (call.IsStatic && (call.SourceRollupId != rollupId || !call.Value.IsZero || !entry.Success))
            throw new EezSettlementException("A static DA action must be a successful, zero-value outbound call.");

        ulong targetRollupId = call.SourceRollupId == rollupId ? EezConstants.L1RollupId : rollupId;
        if (call.SourceRollupId != rollupId && entry.DestinationRollupId != rollupId)
        {
            throw new EezSettlementException($"A DA action's inbound entry targets rollup {entry.DestinationRollupId}, not {rollupId}.");
        }

        return new DaAction(call.SourceRollupId, targetRollupId, call.SourceAddress, call.TargetAddress, call.Value, call.Gas, call.Data,
            entry.Success, entry.ReturnData, call.IsStatic);
    }
}

internal struct DaReader(ReadOnlyMemory<byte> data)
{
    private const int MaxVarintBytes = 5;

    private int _position;

    public readonly int Remaining => data.Length - _position;

    public ReadOnlyMemory<byte> Take(string field, int length)
    {
        if (length > Remaining) throw Invalid($"truncated while reading {field}");

        ReadOnlyMemory<byte> slice = data.Slice(_position, length);
        _position += length;
        return slice;
    }

    public byte Byte(string field) => Take(field, 1).Span[0];

    public ulong UInt64(string field) => BinaryPrimitives.ReadUInt64LittleEndian(Take(field, sizeof(ulong)).Span);

    public void Expect(byte message)
    {
        if (Byte("message type") != message) throw Invalid($"expected message type {message}");
    }

    public ReadOnlyMemory<byte> Bytes(string field, bool padded) => Take(field, Varint(field, padded));

    /// <summary>A <c>uint32</c> in one to five bytes; unless <paramref name="padded"/>, only its shortest form.</summary>
    public int Varint(string field, bool padded)
    {
        uint value = UInt32Varint(field, padded);
        return value <= int.MaxValue ? (int)value : throw Invalid($"{field} {value} is out of range");
    }

    /// <summary>A <c>uint32</c> in one to five bytes; unless <paramref name="padded"/>, only its shortest form.</summary>
    public uint UInt32Varint(string field, bool padded)
    {
        uint value = 0;
        for (int i = 0; i < MaxVarintBytes; i++)
        {
            byte current = Byte(field);
            uint group = current & 0x7fu;
            if (i == MaxVarintBytes - 1 && group > 0x0f) throw Invalid($"varint out of range while reading {field}");

            value |= group << (7 * i);
            if ((current & 0x80) == 0)
            {
                if (!padded && i > 0 && group == 0) throw Invalid($"padded varint while reading {field}");

                return value;
            }
        }

        throw Invalid($"varint too long while reading {field}");
    }

    public readonly void EnsurePlausible(string field, long count, int bytesPerElement)
    {
        if (count > Remaining / bytesPerElement)
        {
            throw Invalid($"{field} {count} exceeds what the {Remaining} remaining bytes can encode");
        }
    }

    public static EezSettlementException Invalid(string reason) => new(EezSettlementFailure.InvalidDaPayload, $"Invalid DA payload: {reason}.");
}

internal static class DaWriter
{
    public static void UInt64(List<byte> output, ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        output.AddRange(bytes);
    }

    public static void Bytes(List<byte> output, ReadOnlySpan<byte> value)
    {
        Varint(output, (uint)value.Length);
        output.AddRange(value);
    }

    public static void Varint(List<byte> output, uint value)
    {
        while (value >= 0x80)
        {
            output.Add((byte)(value | 0x80));
            value >>= 7;
        }

        output.Add((byte)value);
    }
}
