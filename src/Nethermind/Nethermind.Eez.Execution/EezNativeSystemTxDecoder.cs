// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Eez.Execution;

/// <summary>Encodes the selected native envelope with its exact field contract.</summary>
/// <remarks>Envelope validation does not authorize a native occurrence or its execution position.</remarks>
public sealed class EezNativeSystemTxDecoder : BaseTxDecoder
{
    private delegate void DecodeEnvelope(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader reader, Memory<byte> source, RlpBehaviors behaviors);

    private readonly NativeSystemTxFormat _format;
    private readonly DecodeEnvelope _decode;

    public EezNativeSystemTxDecoder(Func<Transaction>? transactionFactory = null)
        : this(NativeSystemTxFormat.RecordedV1, transactionFactory) { }

    internal EezNativeSystemTxDecoder(NativeSystemTxFormat format, Func<Transaction>? transactionFactory = null)
        : base(EezConstants.NativeSystemTxType, transactionFactory)
    {
        _decode = format switch
        {
            NativeSystemTxFormat.Rollup0 => DecodeTransaction<Rollup0Payload>,
            NativeSystemTxFormat.RecordedV1 => DecodeTransaction<RecordedPayload>,
            NativeSystemTxFormat.ContractV3 or NativeSystemTxFormat.ContractV4 or NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7 =>
                DecodeTransaction<Payload>,
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
        _format = format;
    }

    public override void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        try
        {
            _decode(ref transaction, transactionSequence, ref decoderContext, source, rlpBehaviors & ~RlpBehaviors.AllowExtraBytes);
            decoderContext.CheckEnd();
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            throw new RlpReaderException("Native system transaction RLP is truncated.", exception);
        }
    }

    public override void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
        bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0)
    {
        ValidateEnvelope(transaction, _format, forSigning);
        int contentLength = GetPayloadLength(transaction);
        StartTypedTransaction(ref writer, EezConstants.NativeSystemTxType, Rlp.LengthOfSequence(contentLength), rlpBehaviors);
        RlpSequence sequence = writer.StartSequence(contentLength);
        if (_format == NativeSystemTxFormat.RecordedV1) writer.Encode(EezConstants.NativeSystemTxVersion);
        writer.Encode(transaction.ChainId!.Value);
        writer.Encode(transaction.GetEezSourceHash());
        writer.Encode(transaction.GasLimit);
        writer.Encode(transaction.To);
        writer.Encode(in transaction.ValueRef);
        writer.Encode(transaction.Data);
        writer.EndSequence(sequence);
    }

    public override int GetLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning = false,
        bool isEip155Enabled = false, ulong chainId = 0)
    {
        ValidateEnvelope(transaction, _format, forSigning);
        return GetTypedTransactionLength(Rlp.LengthOfSequence(GetPayloadLength(transaction)), rlpBehaviors);
    }

    private int GetPayloadLength(Transaction transaction) =>
        (_format == NativeSystemTxFormat.RecordedV1 ? Rlp.LengthOf(EezConstants.NativeSystemTxVersion) : 0)
        + Rlp.LengthOf(transaction.ChainId!.Value)
        + Rlp.LengthOf(transaction.GetEezSourceHash())
        + Rlp.LengthOf(transaction.GasLimit)
        + Rlp.LengthOf(transaction.To)
        + Rlp.LengthOf(transaction.ValueRef)
        + Rlp.LengthOf(transaction.Data);

    private static void ValidateEnvelope(Transaction transaction, NativeSystemTxFormat format, bool forSigning = false)
    {
        if (forSigning) throw new RlpReaderException("Native system transactions cannot be signed.");
        if (transaction.ChainId is null || transaction.GetEezSourceHash() is null)
            throw new RlpReaderException("Native system transaction chain ID and source hash are required.");
        ulong cap;
        if (transaction.To == ExecutionManager(format))
            cap = EezChainRules.RollupXSystemTxGasCap;
        else if (format == NativeSystemTxFormat.RecordedV1 && transaction.To == EezConstants.L1HistoryAddress && transaction.ValueRef.IsZero)
            cap = EezConstants.L1HistoryTxGasCap;
        else
            throw new RlpReaderException("Native system transaction destination or value is invalid.");
        if (transaction.GasLimit > cap)
            throw new RlpReaderException("Native system transaction exceeds its gas cap.");
    }

    private static void ReadPayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source, NativeSystemTxFormat format)
        where TCanonicalChecks : struct, IFlag
    {
        if (format == NativeSystemTxFormat.RecordedV1 && decoderContext.DecodeULong<TCanonicalChecks>() != EezConstants.NativeSystemTxVersion)
            throw new RlpReaderException("Unsupported native system transaction version.");
        transaction.ChainId = decoderContext.DecodeULong<TCanonicalChecks>();
        transaction.ExtensionData = decoderContext.DecodeKeccak();
        transaction.GasLimit = decoderContext.DecodeULong<TCanonicalChecks>();
        decoderContext.DecodeAddressStructRefNonNull(out AddressStructRef to);
        Address executionManager = ExecutionManager(format);
        if (to == executionManager)
            transaction.To = executionManager;
        else if (format == NativeSystemTxFormat.RecordedV1 && to == EezConstants.L1HistoryAddress)
            transaction.To = EezConstants.L1HistoryAddress;
        else
            throw new RlpReaderException("Native system transaction destination is invalid.");
        transaction.Value = decoderContext.DecodeUInt256<TCanonicalChecks>();
        ValidateEnvelope(transaction, format);
        transaction.Data = decoderContext.DecodeByteArrayMemory<TCanonicalChecks>(source, DataRlpLimit);
        transaction.SenderAddress = Address.SystemUser;
        transaction.Nonce = 0;
        transaction.GasPrice = 0;
        transaction.DecodedMaxFeePerGas = 0;
        transaction.Signature = null;
    }

    private static Address ExecutionManager(NativeSystemTxFormat format) =>
        format == NativeSystemTxFormat.Rollup0 ? EezConstants.Eezl2Address : EezConstants.RollupXEezl2Address;

    private readonly struct Rollup0Payload : ITxPayloadDecoder
    {
        public static void DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            ReadPayload<TCanonicalChecks>(transaction, ref decoderContext, source, NativeSystemTxFormat.Rollup0);

        public static void DecodeTrailing<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            throw new RlpReaderException("Native system transaction carries unexpected trailing fields.");
    }

    private readonly struct Payload : ITxPayloadDecoder
    {
        public static void DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            ReadPayload<TCanonicalChecks>(transaction, ref decoderContext, source, NativeSystemTxFormat.ContractV3);

        public static void DecodeTrailing<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            throw new RlpReaderException("Native system transaction carries unexpected trailing fields.");
    }

    private readonly struct RecordedPayload : ITxPayloadDecoder
    {
        public static void DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            ReadPayload<TCanonicalChecks>(transaction, ref decoderContext, source, NativeSystemTxFormat.RecordedV1);

        public static void DecodeTrailing<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            throw new RlpReaderException("Native system transaction carries unexpected trailing fields.");
    }
}

internal enum NativeSystemTxFormat
{
    Rollup0 = 100,
    RecordedV1 = 1,
    ContractV3 = 3,
    ContractV4 = 4,
    ContractV6 = 6,
    ContractV7 = 7,
}

internal static class NativeSystemTxFormats
{
    internal static bool UsesProxyHistory(this NativeSystemTxFormat format) =>
        format is NativeSystemTxFormat.ContractV6 or NativeSystemTxFormat.ContractV7;
}
