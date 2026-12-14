// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed class NativeHistoryTransaction : Transaction
{
    internal NativeHistoryEnvelope Envelope { get; }
    internal bool IsExecutionView { get; private init; }
    internal bool HasWireFields => !IsExecutionView && (byte)Type == NativeHistoryEnvelope.Type
        && ChainId == Envelope.ChainId && SenderAddress == Address.SystemUser && To == EezConstants.L1HistoryAddress
        && GasLimit == EezConstants.L1HistoryTxGasCap && ValueRef.IsZero && Data.IsEmpty && Nonce == 0
        && ExtensionData is null && Signature is null && GasPrice.IsZero && DecodedMaxFeePerGas.IsZero
        && MaxFeePerBlobGas is null && AccessList is null && AuthorizationList is null && BlobVersionedHashes is null;

    internal NativeHistoryTransaction(NativeHistoryEnvelope envelope)
    {
        Envelope = envelope;
        Type = (TxType)NativeHistoryEnvelope.Type;
        ChainId = envelope.ChainId;
        SenderAddress = Address.SystemUser;
        To = EezConstants.L1HistoryAddress;
        GasLimit = EezConstants.L1HistoryTxGasCap;
    }

    internal NativeHistoryTransaction ForExecution() => new(Envelope)
    {
        Hash = Hash,
        Data = NativeHistoryCall.EncodeBlocks(Envelope),
        IsExecutionView = true
    };
}

internal sealed class NativeHistoryResultTracer : TxTracer
{
    internal bool Valid { get; private set; }

    internal NativeHistoryResultTracer() => IsTracingReceipt = true;

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) =>
        Valid = output.Length == 0 && logs.Length == 0;
}

internal static class NativeProxyHistory
{
    internal static NativeHistoryState ResolveState(ulong storedNumber, ValueHash256 storedHash, RollupXSchedule schedule)
    {
        if (storedNumber == 0)
        {
            if (storedHash != default) throw NativeL1Header.Invalid("block zero cannot be stored in L1 history");
            return new NativeHistoryState(schedule.L1Reference.Number, schedule.L1Reference.Hash.ValueHash256, false);
        }
        if (storedNumber < schedule.L1Reference.Number || storedHash == default)
            throw NativeL1Header.Invalid("invalid L1 history endpoint");
        return new NativeHistoryState(storedNumber, storedHash);
    }

    internal static readonly Address ImplementationAddress = new("0xeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee007a");
    internal static readonly Address AdminAddress = new("0x58ad165846a897f4aba3ec8f07a4a7db434324bf");
    internal static readonly ValueHash256 RuntimeHash = new("0x3725e8abaa83c431d55a24c39d4327791423019e9c8a2702cc68e6201105baf7");
    internal static readonly ValueHash256 ImplementationHash = new("0xb68626890d206c39d46bbb14288d62514b016af441c2b021b3517d04f2036291");
    internal static readonly ValueHash256 AdminHash = new("0x259ebef7fcfb8a540058d029b6f8c2abdb6a8dc62b4fca6b73a79fbde52473b3");
    internal static readonly UInt256 ImplementationSlot = new(new ValueHash256("0x360894a13ba1a3210667c828492db98dca3e2076cc3735a920a3ca505d382bbc").Bytes, isBigEndian: true);
    internal static readonly UInt256 AdminSlot = new(new ValueHash256("0xb53127684a568b3173ae13b9f8a6016e243e63b6e8ee1178d6a717850b5d6103").Bytes, isBigEndian: true);
}

internal static class NativeHistoryCall
{
    internal const int MaxHashes = 64;
    private static readonly byte[] BlocksSelector = Keccak.Compute("importL1Blocks((uint64,bytes32)[])").Bytes[..4].ToArray();

    internal static byte[] EncodeBlocks(NativeHistoryEnvelope envelope)
    {
        ReadOnlySpan<NativeHistoryBlock> blocks = envelope.Blocks;
        byte[] encoded = new byte[4 + 2 * AbiWord.Size + 2 * AbiWord.Size * blocks.Length];
        BlocksSelector.CopyTo(encoded, 0);
        AbiWriter writer = new(encoded.AsSpan(4));
        writer.WriteOffset(AbiWord.Size);
        writer.Write((ulong)blocks.Length);
        foreach (NativeHistoryBlock block in blocks)
        {
            writer.Write(block.Number);
            writer.Write(block.Hash);
        }
        return encoded;
    }
}

internal sealed class NativeHistoryEnvelope
{
    internal const byte Type = 0x46;
    internal const ulong Version = 1;
    private const int HashRlpLength = Hash256.Size + 1;
    private const int PairRlpLength = 43;
    private const int MaxPayloadBytes = 2 * 9 + 3 + NativeHistoryCall.MaxHashes * PairRlpLength;
    private readonly NativeHistoryBlock[] _blocks;
    private readonly int _recordsLength;

    internal ulong ChainId { get; }
    internal ReadOnlySpan<NativeHistoryBlock> Blocks => _blocks;

    private NativeHistoryEnvelope(ulong chainId, NativeHistoryBlock[] blocks)
    {
        ChainId = chainId;
        _blocks = blocks;
        foreach (NativeHistoryBlock block in blocks)
            _recordsLength += Rlp.LengthOfSequence(Rlp.LengthOf(block.Number) + HashRlpLength);
    }

    internal static NativeHistoryEnvelope CreateBlocks(ulong chainId, ReadOnlySpan<NativeHistoryBlock> blocks)
    {
        ValidateBlocks(blocks);
        return new NativeHistoryEnvelope(chainId, blocks.ToArray());
    }

    internal static NativeHistoryEnvelope Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < 3 || encoded.Length > MaxPayloadBytes + 4 || encoded[0] != Type) throw Invalid("type or envelope length");
        try
        {
            RlpReader outer = new(encoded[1..]);
            RlpReader reader = outer.EnterSequence(out int payloadLength);
            if (reader.Remaining > MaxPayloadBytes || payloadLength != encoded.Length - 1) throw Invalid("outer list length");
            if (reader.DecodeULong() != Version) throw Invalid("unsupported version");
            ulong chainId = reader.DecodeULong();
            RlpReader records = reader.EnterSequence(out int recordsLength);
            int length = records.Remaining;
            if (length == 0) throw Invalid("record list length");
            if (length > NativeHistoryCall.MaxHashes * PairRlpLength) throw Invalid("block list length");
            int count = records.CountItems(NativeHistoryCall.MaxHashes);
            if (count == 0) throw Invalid("block count");
            NativeHistoryBlock[] blocks = new NativeHistoryBlock[count];
            for (int index = 0; index < count; index++)
            {
                RlpReader pair = records.EnterSequence(out int pairLength);
                blocks[index] = new NativeHistoryBlock(pair.DecodeULong(), pair.DecodeValueKeccakNonNull());
                records.ExitSequence(in pair, pairLength);
            }
            ValidateBlocks(blocks);
            NativeHistoryEnvelope result = new(chainId, blocks);
            reader.ExitSequence(in records, recordsLength);
            outer.ExitSequence(in reader, payloadLength);
            outer.CheckEnd();
            return result;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new RlpReaderException("History envelope RLP is invalid.", exception);
        }
    }

    internal int PayloadLength => Rlp.LengthOf(Version) + Rlp.LengthOf(ChainId)
        + Rlp.LengthOfSequence(_recordsLength);

    internal void EncodePayload(ref RlpWriter writer)
    {
        RlpSequence envelope = writer.StartSequence(PayloadLength);
        writer.Encode(Version);
        writer.Encode(ChainId);
        RlpSequence records = writer.StartSequence(_recordsLength);
        foreach (NativeHistoryBlock block in _blocks)
        {
            RlpSequence pair = writer.StartSequence(Rlp.LengthOf(block.Number) + HashRlpLength);
            writer.Encode(block.Number);
            writer.Encode(block.Hash);
            writer.EndSequence(pair);
        }
        writer.EndSequence(records);
        writer.EndSequence(envelope);
    }

    internal byte[] Encode()
    {
        byte[] encoded = new byte[1 + Rlp.LengthOfSequence(PayloadLength)];
        encoded[0] = Type;
        RlpWriter writer = RlpWriter.ContentWriter(encoded.AsSpan(1));
        EncodePayload(ref writer);
        return encoded;
    }

    private static void ValidateBlocks(ReadOnlySpan<NativeHistoryBlock> blocks)
    {
        if (blocks.IsEmpty || blocks.Length > NativeHistoryCall.MaxHashes) throw Invalid("block count");
        ulong previous = 0;
        foreach (NativeHistoryBlock block in blocks)
        {
            if (block.Number <= previous || block.Hash == default) throw Invalid("history block number or hash");
            previous = block.Number;
        }
    }

    private static RlpReaderException Invalid(string reason) => new($"Invalid native history envelope: {reason}.");
}

internal readonly record struct NativeHistoryBlock(ulong Number, ValueHash256 Hash);

internal sealed class NativeHistorySchedule
{
    internal ulong FirstCutoff { get; }
    internal ulong BlockInterval { get; }
    internal ulong Interval { get; }
    internal ulong Delay { get; }
    internal ulong BootstrapCutoff => FirstCutoff - Interval;

    internal NativeHistorySchedule(ulong firstCutoff, ulong blockInterval, uint positions, uint offset)
    {
        if (blockInterval == 0 || positions < 2 || offset >= positions || blockInterval > ulong.MaxValue / positions)
            throw new ArgumentException("Invalid history update schedule.");
        ulong interval = blockInterval * positions;
        ulong delay = blockInterval * ((ulong)offset + 1);
        if (firstCutoff < interval || firstCutoff > ulong.MaxValue - delay)
            throw new ArgumentException("History bootstrap or first update exceeds the timestamp range.");
        FirstCutoff = firstCutoff;
        BlockInterval = blockInterval;
        Interval = interval;
        Delay = delay;
    }

    internal ulong SourceCutoff(ulong timestamp)
    {
        if (timestamp < FirstCutoff || (timestamp - FirstCutoff) % BlockInterval != 0)
            throw new ArgumentException("L2 timestamp is outside the history schedule.");
        ulong elapsed = timestamp - FirstCutoff;
        return elapsed < Delay ? BootstrapCutoff : FirstCutoff + ((elapsed - Delay) / Interval) * Interval;
    }

    /// <exception cref="InvalidBlockException">The block's history import is invalid whatever L1 serves.</exception>
    /// <exception cref="EezSettlementException">The import differs from the L1 headers in <paramref name="chain"/>.</exception>
    internal NativeHistoryExecution VerifyBlocks(BlockHeader header, in NativeHistoryState state, NativeL1HeaderChain chain, NativeHistoryEnvelope? envelope)
    {
        ulong cutoff = CheckImport(header, in state, envelope, out _);
        NativeL1Header source = chain.At(state.Endpoint);
        if (source.Hash != state.EndpointHash)
            throw NativeL1Header.Invalid("parent history state mismatch");
        if (envelope is not null)
        {
            foreach (NativeHistoryBlock block in envelope.Blocks)
            {
                source = chain.At(block.Number);
                if (source.Hash != block.Hash)
                    throw NativeL1Header.Invalid("history transaction differs from authenticated headers");
            }
        }
        if (source.Timestamp > cutoff) throw OriginAfterCutoff(header);
        return new NativeHistoryExecution(source.Number, source.Hash, source.PrevRandao, state.Imported || envelope is not null);
    }

    /// <returns>The last L1 block the import of <paramref name="header"/> reads.</returns>
    /// <exception cref="InvalidBlockException">The block's history import is invalid whatever L1 serves.</exception>
    internal ulong LastBlockRead(BlockHeader header, in NativeHistoryState state, NativeHistoryEnvelope? envelope, RollupXSchedule rollup)
    {
        ulong cutoff = CheckImport(header, in state, envelope, out ulong last);
        if (envelope is null) return last;
        RollupXL1Reference reference = rollup.L1Reference;
        if (cutoff < reference.Timestamp || (rollup.HasPinnedL1Slot && last - reference.Number > (cutoff - reference.Timestamp) / rollup.L1SlotSeconds))
            throw OriginAfterCutoff(header);
        return last;
    }

    /// <summary>The checks of a history import that depend only on the block and its parent state.</summary>
    /// <returns>The delayed cutoff of the block.</returns>
    private ulong CheckImport(BlockHeader header, in NativeHistoryState state, NativeHistoryEnvelope? envelope, out ulong last)
    {
        ulong timestamp = header.Timestamp;
        if (timestamp <= FirstCutoff || (timestamp - FirstCutoff) % BlockInterval != 0)
            throw Invalid(header, "history requires an aligned post-genesis timestamp");
        ulong cutoff = SourceCutoff(timestamp);
        last = state.Endpoint;
        if (envelope is null) return cutoff;
        if (timestamp - cutoff != Delay) throw Invalid(header, "off-schedule history transaction");
        ulong previous = state.Imported ? state.Endpoint : 0;
        foreach (NativeHistoryBlock block in envelope.Blocks)
        {
            if (block.Number <= previous || block.Number < state.Endpoint)
                throw Invalid(header, "history block numbers do not increase");
            previous = block.Number;
        }
        last = previous;
        return cutoff;
    }

    internal static InvalidBlockException OriginAfterCutoff(BlockHeader header) => Invalid(header, "origin is newer than delayed cutoff");

    private static InvalidBlockException Invalid(BlockHeader header, string reason) => new(header, $"Invalid native history: {reason}.");
}

internal readonly record struct NativeHistoryState(ulong Endpoint, ValueHash256 EndpointHash, bool Imported = true);

internal readonly record struct NativeHistoryExecution(ulong OriginNumber, ValueHash256 OriginHash,
    ValueHash256 PrevRandao, bool Imported = false);
