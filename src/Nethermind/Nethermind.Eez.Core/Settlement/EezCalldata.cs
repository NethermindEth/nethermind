// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// Calldata of the EEZ entry points a settled window carries, and the hashes the proof commits to. Decoding accepts
/// only the canonical encoding, so the bytes that were decoded are exactly the bytes a signature covers. Only
/// <see cref="DecodePostedBatch"/>, which reads a batch found on L1, accepts every encoding the upstream L1 scan accepts.
/// </summary>
public static class EezCalldata
{
    public const uint PostAndVerifyBatchSelector = 0xe4a480e4;
    public const uint ExecuteIncomingCrossChainCallSelector = 0xc3fb5f3d;
    public const uint LoadExecutionTableSelector = 0xbf2eebd3;

    private const int Word = AbiWord.Size;
    private const int SelectorSize = sizeof(uint);
    private const int TableHead = 2 * Word;

    /// <summary>Reads a complete canonical batch call, including its function selector.</summary>
    /// <exception cref="EezAbiException">The calldata does not decode, or is not the canonical encoding of what it decodes to.</exception>
    public static PostBatch DecodePostAndVerifyBatch(ReadOnlySpan<byte> calldata)
    {
        AbiReader reader = new(Parameters(calldata, PostAndVerifyBatchSelector), canonical: true);
        PostBatch batch = EezAbi.ReadPostBatch(ref reader, reader.ReadOffset(0, 0));
        EnsureCanonical(calldata, EncodePostAndVerifyBatch(batch));
        return batch;
    }

    /// <summary>Reads a batch call posted on L1 as the upstream L1 scan does; the Rollup0 scan validates value words.</summary>
    /// <exception cref="EezAbiException">The selector is wrong, an offset or length points past the data, or a validated value is not clean.</exception>
    public static PostBatch DecodePostedBatch(ReadOnlySpan<byte> calldata, bool validate)
    {
        AbiReader reader = new(Parameters(calldata, PostAndVerifyBatchSelector), validate);
        return EezAbi.ReadPostBatch(ref reader, reader.ReadOffset(0, 0));
    }

    /// <summary>Reads the <c>rollupIds</c> of a <c>BatchPosted(bytes32,uint64[])</c> log's data.</summary>
    /// <exception cref="EezAbiException">The data does not decode, or a validated id is not clean.</exception>
    public static ulong[] DecodeBatchPostedRollupIds(ReadOnlySpan<byte> data, bool validate)
    {
        AbiReader reader = new(data, validate);
        int at = reader.ReadOffset(Word, 0);
        ulong[] ids = new ulong[reader.ReadCount(at, 1, Word)];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = reader.ReadUInt64(at + Word + i * Word);
        }

        return ids;
    }

    /// <summary>Encodes a batch call with its selector and canonical ABI field order.</summary>
    public static byte[] EncodePostAndVerifyBatch(PostBatch batch)
    {
        byte[] calldata = new byte[SelectorSize + Word + EezAbi.Size(batch)];
        BinaryPrimitives.WriteUInt32BigEndian(calldata, PostAndVerifyBatchSelector);
        AbiWriter writer = new(calldata.AsSpan(SelectorSize));
        writer.WriteOffset(Word);
        EezAbi.Write(ref writer, batch);
        return calldata;
    }

    /// <summary>Reads a complete canonical incoming-call delivery, including its function selector.</summary>
    /// <exception cref="EezAbiException">The calldata does not decode, or is not the canonical encoding of what it decodes to.</exception>
    public static IncomingCrossChainCall DecodeExecuteIncomingCrossChainCall(ReadOnlySpan<byte> calldata)
    {
        (L2ExecutionEntry[] entries, L2StaticExecutionEntry[] staticEntries) = DecodeTable(calldata, ExecuteIncomingCrossChainCallSelector);
        IncomingCrossChainCall call = new(entries, staticEntries);
        EnsureCanonical(calldata, EncodeExecuteIncomingCrossChainCall(call));
        return call;
    }

    /// <summary>Encodes an incoming-call delivery with its selector and canonical ABI field order.</summary>
    public static byte[] EncodeExecuteIncomingCrossChainCall(IncomingCrossChainCall call) =>
        EncodeTable(ExecuteIncomingCrossChainCallSelector, call.Entries, call.StaticEntries);

    /// <summary>Reads a complete canonical execution-table call, including its function selector.</summary>
    /// <exception cref="EezAbiException">The calldata does not decode, or is not the canonical encoding of what it decodes to.</exception>
    public static ExecutionTable DecodeLoadExecutionTable(ReadOnlySpan<byte> calldata)
    {
        (L2ExecutionEntry[] entries, L2StaticExecutionEntry[] staticEntries) = DecodeTable(calldata, LoadExecutionTableSelector);
        ExecutionTable table = new(entries, staticEntries);
        EnsureCanonical(calldata, EncodeLoadExecutionTable(table));
        return table;
    }

    /// <summary>Encodes an execution table with its selector and canonical ABI field order.</summary>
    public static byte[] EncodeLoadExecutionTable(ExecutionTable table) => EncodeTable(LoadExecutionTableSelector, table.Entries, table.StaticEntries);

    /// <summary>The <c>(ExecutionEntry[], StaticExecutionEntryL2[])</c> arguments both L2 system calls take.</summary>
    private static (L2ExecutionEntry[] Entries, L2StaticExecutionEntry[] StaticEntries) DecodeTable(ReadOnlySpan<byte> calldata, uint selector)
    {
        AbiReader reader = new(Parameters(calldata, selector), canonical: true);
        return (EezAbi.ReadDynamicArray(ref reader, 0, 0, EezAbi.L2ExecutionEntryToken, EezAbi.ReadL2ExecutionEntry),
            EezAbi.ReadDynamicArray(ref reader, Word, 0, EezAbi.L2StaticExecutionEntryToken, EezAbi.ReadL2StaticExecutionEntry));
    }

    private static byte[] EncodeTable(uint selector, L2ExecutionEntry[] entries, L2StaticExecutionEntry[] staticEntries)
    {
        int entriesOffset = TableHead;
        int staticEntriesOffset = entriesOffset + EezAbi.DynamicArraySize(entries, EezAbi.Size);
        int length = staticEntriesOffset + EezAbi.DynamicArraySize(staticEntries, EezAbi.Size);
        byte[] calldata = new byte[SelectorSize + length];
        BinaryPrimitives.WriteUInt32BigEndian(calldata, selector);
        AbiWriter writer = new(calldata.AsSpan(SelectorSize));
        writer.WriteOffset(entriesOffset);
        writer.WriteOffset(staticEntriesOffset);
        EezAbi.WriteDynamicArray(ref writer, entries, EezAbi.Size, EezAbi.Write);
        EezAbi.WriteDynamicArray(ref writer, staticEntries, EezAbi.Size, EezAbi.Write);
        return calldata;
    }

    /// <summary><c>keccak256(abi.encode(entry))</c>, the commitment the public inputs hash binds per entry.</summary>
    public static ValueHash256 EntryHash(ExecutionEntry entry) => ValueKeccak.Compute(EncodeEntry(entry));

    /// <summary><c>abi.encode(entry)</c>.</summary>
    public static byte[] EncodeEntry(ExecutionEntry entry)
    {
        byte[] encoded = new byte[Word + EezAbi.Size(entry)];
        AbiWriter writer = new(encoded);
        writer.WriteOffset(Word);
        EezAbi.Write(ref writer, entry);
        return encoded;
    }

    /// <summary><c>keccak256(abi.encode(entry))</c> for a static entry.</summary>
    public static ValueHash256 StaticEntryHash(StaticExecutionEntry entry)
    {
        byte[] encoded = new byte[Word + EezAbi.Size(entry)];
        AbiWriter writer = new(encoded);
        writer.WriteOffset(Word);
        EezAbi.Write(ref writer, entry);
        return ValueKeccak.Compute(encoded);
    }

    private static ReadOnlySpan<byte> Parameters(ReadOnlySpan<byte> calldata, uint selector)
    {
        if (calldata.Length < SelectorSize || BinaryPrimitives.ReadUInt32BigEndian(calldata) != selector)
        {
            throw new EezAbiException($"Calldata does not call selector 0x{selector:x8}.");
        }

        return calldata[SelectorSize..];
    }

    private static void EnsureCanonical(ReadOnlySpan<byte> calldata, ReadOnlySpan<byte> reencoded)
    {
        if (!calldata.SequenceEqual(reencoded))
        {
            throw new EezAbiException("Calldata is not the canonical encoding of what it decodes to.");
        }
    }
}
