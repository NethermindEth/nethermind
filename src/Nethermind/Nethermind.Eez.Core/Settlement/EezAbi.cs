// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// ABI encoding of the EEZ settlement types. Every tuple is sized first, so encoding writes each byte once. Decoding
/// follows the upstream decoder: see <see cref="AbiReader"/>.
/// </summary>
internal static class EezAbi
{
    private const int Word = AbiWord.Size;

    private const int CrossChainCallHead = 8 * Word;
    private const int ExpectedCallHead = 5 * Word;
    private const int ExecutionEntryHead = 8 * Word;
    private const int StaticExecutionEntryHead = 7 * Word;
    private const int RollupProofSystemsHead = 2 * Word;
    private const int PostBatchHead = 12 * Word;
    private const int L2ExecutionEntryHead = 6 * Word;
    private const int L2StaticExecutionEntryHead = 6 * Word;
    private const int RollupUpdateSize = 4 * Word;
    private const int ExpectedRootSize = 2 * Word;
    private const int RollupUpdateWords = RollupUpdateSize / Word;
    private const int ExpectedRootWords = ExpectedRootSize / Word;

    private const int BytesToken = 16;
    private const int ArrayToken = 24;
    private const int CrossChainCallToken = 7 * Word + BytesToken;
    private const int ExpectedCallToken = 3 * Word + ArrayToken + BytesToken;
    private const int ExecutionEntryToken = 4 * Word + 3 * ArrayToken + BytesToken;
    private const int StaticExecutionEntryToken = 4 * Word + 2 * ArrayToken + BytesToken;
    private const int RollupProofSystemsToken = Word + ArrayToken;
    public const int L2ExecutionEntryToken = 3 * Word + 2 * ArrayToken + BytesToken;
    public const int L2StaticExecutionEntryToken = 4 * Word + ArrayToken + BytesToken;

    public delegate T TupleReader<T>(ref AbiReader reader, int start);

    public delegate void TupleWriter<T>(ref AbiWriter writer, T value);

    // ── sizes ─────────────────────────────────────────────────────

    public static int Size(byte[] data) => Word + AbiWord.PaddedLength(data.Length);

    public static int Size(CrossChainCall call) => CrossChainCallHead + Size(call.Data);

    public static int Size(ExpectedCall call) => ExpectedCallHead + DynamicArraySize(call.Calls, Size) + Size(call.ReturnData);

    public static int Size(ExecutionEntry entry) =>
        ExecutionEntryHead
        + StaticArraySize(entry.RollupUpdates.Length, RollupUpdateSize)
        + DynamicArraySize(entry.Calls, Size)
        + DynamicArraySize(entry.ExpectedCalls, Size)
        + Size(entry.ReturnData);

    public static int Size(StaticExecutionEntry entry) =>
        StaticExecutionEntryHead
        + StaticArraySize(entry.ExpectedRoots.Length, ExpectedRootSize)
        + DynamicArraySize(entry.Calls, Size)
        + Size(entry.ReturnData);

    public static int Size(RollupProofSystems rollup) => RollupProofSystemsHead + StaticArraySize(rollup.ProofSystemIndexes.Length, Word);

    public static int Size(PostBatch batch) =>
        PostBatchHead
        + StaticArraySize(batch.ExpectedRoots.Length, ExpectedRootSize)
        + DynamicArraySize(batch.Entries, Size)
        + DynamicArraySize(batch.StaticEntries, Size)
        + StaticArraySize(batch.ProofSystems.Length, Word)
        + DynamicArraySize(batch.RollupIdsWithProofSystems, Size)
        + StaticArraySize(batch.BlobIndices.Length, Word)
        + Size(batch.CallData)
        + DynamicArraySize(batch.Proofs, Size);

    public static int Size(L2ExecutionEntry entry) =>
        L2ExecutionEntryHead + DynamicArraySize(entry.IncomingCalls, Size) + DynamicArraySize(entry.ExpectedOutgoingCalls, Size) + Size(entry.ReturnData);

    public static int Size(L2StaticExecutionEntry entry) =>
        L2StaticExecutionEntryHead + DynamicArraySize(entry.IncomingCalls, Size) + Size(entry.ReturnData);

    public static int DynamicArraySize<T>(T[] items, Func<T, int> size)
    {
        int total = Word + items.Length * Word;
        foreach (T item in items)
        {
            total += size(item);
        }

        return total;
    }

    private static int StaticArraySize(int count, int elementSize) => Word + count * elementSize;

    // ── writers ───────────────────────────────────────────────────

    public static void Write(ref AbiWriter writer, CrossChainCall call)
    {
        writer.Write(call.RevertNextNCalls);
        writer.Write(call.IsStatic);
        writer.Write(call.Gas);
        writer.Write(call.SourceAddress);
        writer.Write(call.SourceRollupId);
        writer.Write(call.TargetAddress);
        writer.Write(call.Value);
        writer.WriteOffset(CrossChainCallHead);
        writer.WriteBytes(call.Data);
    }

    public static void Write(ref AbiWriter writer, ExpectedCall call)
    {
        int calls = ExpectedCallHead;
        int returnData = calls + DynamicArraySize(call.Calls, Size);
        writer.Write(call.ExpectedHash);
        writer.WriteOffset(calls);
        writer.Write(call.RevertedOrStaticRollingHash);
        writer.Write(call.Success);
        writer.WriteOffset(returnData);
        WriteDynamicArray(ref writer, call.Calls, Size, Write);
        writer.WriteBytes(call.ReturnData);
    }

    public static void Write(ref AbiWriter writer, ExecutionEntry entry)
    {
        int rollupUpdates = ExecutionEntryHead;
        int calls = rollupUpdates + StaticArraySize(entry.RollupUpdates.Length, RollupUpdateSize);
        int expectedCalls = calls + DynamicArraySize(entry.Calls, Size);
        int returnData = expectedCalls + DynamicArraySize(entry.ExpectedCalls, Size);
        writer.WriteOffset(rollupUpdates);
        writer.Write(entry.ProxyEntryHash);
        writer.WriteOffset(calls);
        writer.WriteOffset(expectedCalls);
        writer.Write(entry.RollingHash);
        writer.Write(entry.DestinationRollupId);
        writer.Write(entry.Success);
        writer.WriteOffset(returnData);
        writer.Write((ulong)entry.RollupUpdates.Length);
        foreach (RollupUpdate update in entry.RollupUpdates)
        {
            writer.Write(update.RollupId);
            writer.Write(update.EtherDelta);
            writer.Write(update.CurrentRoot);
            writer.Write(update.NewRoot);
        }

        WriteDynamicArray(ref writer, entry.Calls, Size, Write);
        WriteDynamicArray(ref writer, entry.ExpectedCalls, Size, Write);
        writer.WriteBytes(entry.ReturnData);
    }

    public static void Write(ref AbiWriter writer, StaticExecutionEntry entry)
    {
        int roots = StaticExecutionEntryHead;
        int calls = roots + StaticArraySize(entry.ExpectedRoots.Length, ExpectedRootSize);
        int returnData = calls + DynamicArraySize(entry.Calls, Size);
        writer.WriteOffset(roots);
        writer.Write(entry.ProxyEntryHash);
        writer.WriteOffset(calls);
        writer.Write(entry.RollingHash);
        writer.Write(entry.DestinationRollupId);
        writer.Write(entry.Success);
        writer.WriteOffset(returnData);
        WriteExpectedRoots(ref writer, entry.ExpectedRoots);
        WriteDynamicArray(ref writer, entry.Calls, Size, Write);
        writer.WriteBytes(entry.ReturnData);
    }

    public static void Write(ref AbiWriter writer, RollupProofSystems rollup)
    {
        writer.Write(rollup.RollupId);
        writer.WriteOffset(RollupProofSystemsHead);
        writer.Write((ulong)rollup.ProofSystemIndexes.Length);
        foreach (ulong index in rollup.ProofSystemIndexes)
        {
            writer.Write(index);
        }
    }

    public static void Write(ref AbiWriter writer, PostBatch batch)
    {
        int roots = PostBatchHead;
        int entries = roots + StaticArraySize(batch.ExpectedRoots.Length, ExpectedRootSize);
        int staticEntries = entries + DynamicArraySize(batch.Entries, Size);
        int proofSystems = staticEntries + DynamicArraySize(batch.StaticEntries, Size);
        int rollups = proofSystems + StaticArraySize(batch.ProofSystems.Length, Word);
        int blobIndices = rollups + DynamicArraySize(batch.RollupIdsWithProofSystems, Size);
        int callData = blobIndices + StaticArraySize(batch.BlobIndices.Length, Word);
        int proofs = callData + Size(batch.CallData);
        writer.WriteOffset(roots);
        writer.WriteOffset(entries);
        writer.WriteOffset(staticEntries);
        writer.Write(batch.ImmediateEntryCount);
        writer.Write(batch.ImmediateStaticEntryCount);
        writer.WriteOffset(proofSystems);
        writer.WriteOffset(rollups);
        writer.WriteOffset(blobIndices);
        writer.WriteOffset(callData);
        writer.WriteOffset(proofs);
        writer.Write(batch.BlockNumber);
        writer.Write(batch.BindMsgSenderInPublicInput);
        WriteExpectedRoots(ref writer, batch.ExpectedRoots);
        WriteDynamicArray(ref writer, batch.Entries, Size, Write);
        WriteDynamicArray(ref writer, batch.StaticEntries, Size, Write);
        writer.Write((ulong)batch.ProofSystems.Length);
        foreach (Address proofSystem in batch.ProofSystems)
        {
            writer.Write(proofSystem);
        }

        WriteDynamicArray(ref writer, batch.RollupIdsWithProofSystems, Size, Write);
        writer.Write((ulong)batch.BlobIndices.Length);
        foreach (UInt256 blobIndex in batch.BlobIndices)
        {
            writer.Write(blobIndex);
        }

        writer.WriteBytes(batch.CallData);
        WriteDynamicArray(ref writer, batch.Proofs, Size, static (ref AbiWriter w, byte[] proof) => w.WriteBytes(proof));
    }

    public static void Write(ref AbiWriter writer, L2ExecutionEntry entry)
    {
        int incoming = L2ExecutionEntryHead;
        int outgoing = incoming + DynamicArraySize(entry.IncomingCalls, Size);
        int returnData = outgoing + DynamicArraySize(entry.ExpectedOutgoingCalls, Size);
        writer.Write(entry.ProxyEntryHash);
        writer.WriteOffset(incoming);
        writer.WriteOffset(outgoing);
        writer.Write(entry.RollingHash);
        writer.Write(entry.Success);
        writer.WriteOffset(returnData);
        WriteDynamicArray(ref writer, entry.IncomingCalls, Size, Write);
        WriteDynamicArray(ref writer, entry.ExpectedOutgoingCalls, Size, Write);
        writer.WriteBytes(entry.ReturnData);
    }

    public static void Write(ref AbiWriter writer, L2StaticExecutionEntry entry)
    {
        int incoming = L2StaticExecutionEntryHead;
        int returnData = incoming + DynamicArraySize(entry.IncomingCalls, Size);
        writer.Write(entry.ExpectedEntryIndex);
        writer.Write(entry.ProxyEntryHash);
        writer.WriteOffset(incoming);
        writer.Write(entry.RollingHash);
        writer.Write(entry.Success);
        writer.WriteOffset(returnData);
        WriteDynamicArray(ref writer, entry.IncomingCalls, Size, Write);
        writer.WriteBytes(entry.ReturnData);
    }

    public static void WriteDynamicArray<T>(ref AbiWriter writer, T[] items, Func<T, int> size, TupleWriter<T> write)
    {
        writer.Write((ulong)items.Length);
        int offset = items.Length * Word;
        foreach (T item in items)
        {
            writer.WriteOffset(offset);
            offset += size(item);
        }

        foreach (T item in items)
        {
            write(ref writer, item);
        }
    }

    private static void WriteExpectedRoots(ref AbiWriter writer, ExpectedRoot[] roots)
    {
        writer.Write((ulong)roots.Length);
        foreach (ExpectedRoot root in roots)
        {
            writer.Write(root.RollupId);
            writer.Write(root.Root);
        }
    }

    // ── readers ───────────────────────────────────────────────────

    public static CrossChainCall ReadCrossChainCall(ref AbiReader reader, int start) =>
        new(reader.ReadUInt16(start), reader.ReadBool(start + Word), reader.ReadUInt64(start + 2 * Word), reader.ReadAddress(start + 3 * Word),
            reader.ReadUInt64(start + 4 * Word), reader.ReadAddress(start + 5 * Word), reader.ReadUInt256(start + 6 * Word),
            reader.ReadBytes(reader.ReadOffset(start + 7 * Word, start)));

    public static ExpectedCall ReadExpectedCall(ref AbiReader reader, int start) =>
        new(reader.ReadHash(start), ReadDynamicArray(ref reader, start + Word, start, CrossChainCallToken, ReadCrossChainCall), reader.ReadHash(start + 2 * Word),
            reader.ReadBool(start + 3 * Word), reader.ReadBytes(reader.ReadOffset(start + 4 * Word, start)));

    public static ExecutionEntry ReadExecutionEntry(ref AbiReader reader, int start) =>
        new(ReadStaticArray(ref reader, start, start, RollupUpdateWords, ReadRollupUpdate), reader.ReadHash(start + Word),
            ReadDynamicArray(ref reader, start + 2 * Word, start, CrossChainCallToken, ReadCrossChainCall),
            ReadDynamicArray(ref reader, start + 3 * Word, start, ExpectedCallToken, ReadExpectedCall), reader.ReadHash(start + 4 * Word),
            reader.ReadUInt64(start + 5 * Word), reader.ReadBool(start + 6 * Word), reader.ReadBytes(reader.ReadOffset(start + 7 * Word, start)));

    public static StaticExecutionEntry ReadStaticExecutionEntry(ref AbiReader reader, int start) =>
        new(ReadStaticArray(ref reader, start, start, ExpectedRootWords, ReadExpectedRoot), reader.ReadHash(start + Word),
            ReadDynamicArray(ref reader, start + 2 * Word, start, CrossChainCallToken, ReadCrossChainCall), reader.ReadHash(start + 3 * Word),
            reader.ReadUInt64(start + 4 * Word), reader.ReadBool(start + 5 * Word), reader.ReadBytes(reader.ReadOffset(start + 6 * Word, start)));

    public static RollupProofSystems ReadRollupProofSystems(ref AbiReader reader, int start) =>
        new(reader.ReadUInt64(start), ReadStaticArray(ref reader, start + Word, start, 1, static (ref AbiReader r, int at) => r.ReadUInt64(at)));

    public static PostBatch ReadPostBatch(ref AbiReader reader, int start) =>
        new(ReadStaticArray(ref reader, start, start, ExpectedRootWords, ReadExpectedRoot),
            ReadDynamicArray(ref reader, start + Word, start, ExecutionEntryToken, ReadExecutionEntry),
            ReadDynamicArray(ref reader, start + 2 * Word, start, StaticExecutionEntryToken, ReadStaticExecutionEntry),
            reader.ReadUInt256(start + 3 * Word), reader.ReadUInt256(start + 4 * Word),
            ReadStaticArray(ref reader, start + 5 * Word, start, 1, static (ref AbiReader r, int at) => r.ReadAddress(at)),
            ReadDynamicArray(ref reader, start + 6 * Word, start, RollupProofSystemsToken, ReadRollupProofSystems),
            ReadStaticArray(ref reader, start + 7 * Word, start, 1, static (ref AbiReader r, int at) => r.ReadUInt256(at)),
            reader.ReadBytes(reader.ReadOffset(start + 8 * Word, start)),
            ReadDynamicArray(ref reader, start + 9 * Word, start, BytesToken, static (ref AbiReader r, int at) => r.ReadBytes(at)),
            reader.ReadUInt64(start + 10 * Word), reader.ReadBool(start + 11 * Word));

    public static L2ExecutionEntry ReadL2ExecutionEntry(ref AbiReader reader, int start) =>
        new(reader.ReadHash(start), ReadDynamicArray(ref reader, start + Word, start, CrossChainCallToken, ReadCrossChainCall),
            ReadDynamicArray(ref reader, start + 2 * Word, start, ExpectedCallToken, ReadExpectedCall), reader.ReadHash(start + 3 * Word),
            reader.ReadBool(start + 4 * Word), reader.ReadBytes(reader.ReadOffset(start + 5 * Word, start)));

    public static L2StaticExecutionEntry ReadL2StaticExecutionEntry(ref AbiReader reader, int start) =>
        new(reader.ReadUInt256(start), reader.ReadHash(start + Word),
            ReadDynamicArray(ref reader, start + 2 * Word, start, CrossChainCallToken, ReadCrossChainCall), reader.ReadHash(start + 3 * Word), reader.ReadBool(start + 4 * Word), reader.ReadBytes(reader.ReadOffset(start + 5 * Word, start)));

    public static T[] ReadDynamicArray<T>(ref AbiReader reader, int position, int tupleStart, int tokenSize, TupleReader<T> read)
    {
        int at = reader.ReadOffset(position, tupleStart);
        int count = reader.ReadCount(at, 1, tokenSize);
        int elements = at + Word;
        T[] items = new T[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = read(ref reader, reader.ReadOffset(elements + i * Word, elements));
        }

        return items;
    }

    private static T[] ReadStaticArray<T>(ref AbiReader reader, int position, int tupleStart, int words, TupleReader<T> read)
    {
        int at = reader.ReadOffset(position, tupleStart);
        int count = reader.ReadCount(at, words, words * Word);
        T[] items = new T[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = read(ref reader, at + Word + i * words * Word);
        }

        return items;
    }

    private static RollupUpdate ReadRollupUpdate(ref AbiReader reader, int at) =>
        new(reader.ReadUInt64(at), reader.ReadHash(at + 2 * Word), reader.ReadHash(at + 3 * Word), reader.ReadInt192(at + Word));

    private static ExpectedRoot ReadExpectedRoot(ref AbiReader reader, int at) => new(reader.ReadUInt64(at), reader.ReadHash(at + Word));
}
