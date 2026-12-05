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
public sealed class EezNativeSystemTxDecoder(Address executionManager, Func<Transaction>? transactionFactory = null)
    : BaseTxDecoder(EezConstants.NativeSystemTxType, transactionFactory)
{

    public override void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        try
        {
            DecodeTransaction<Payload>(ref transaction, transactionSequence, ref decoderContext, source, rlpBehaviors & ~RlpBehaviors.AllowExtraBytes);
            decoderContext.CheckEnd();
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            throw new RlpReaderException("Native system transaction RLP is truncated.", exception);
        }
        if (transaction!.To != executionManager)
            throw new RlpReaderException("Native system transaction destination is invalid.");
        transaction.To = executionManager;
    }

    public override void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
        bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0)
    {
        ValidateEnvelope(transaction, executionManager, forSigning);
        int contentLength = GetPayloadLength(transaction);
        StartTypedTransaction(ref writer, EezConstants.NativeSystemTxType, Rlp.LengthOfSequence(contentLength), rlpBehaviors);
        RlpSequence sequence = writer.StartSequence(contentLength);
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
        ValidateEnvelope(transaction, executionManager, forSigning);
        return GetTypedTransactionLength(Rlp.LengthOfSequence(GetPayloadLength(transaction)), rlpBehaviors);
    }

    private static int GetPayloadLength(Transaction transaction) =>
        Rlp.LengthOf(transaction.ChainId!.Value)
        + Rlp.LengthOf(transaction.GetEezSourceHash())
        + Rlp.LengthOf(transaction.GasLimit)
        + Rlp.LengthOf(transaction.To)
        + Rlp.LengthOf(transaction.ValueRef)
        + Rlp.LengthOf(transaction.Data);

    private static void ValidateEnvelope(Transaction transaction, Address? executionManager, bool forSigning = false)
    {
        if (forSigning) throw new RlpReaderException("Native system transactions cannot be signed.");
        if (transaction.ChainId is null || transaction.GetEezSourceHash() is null)
            throw new RlpReaderException("Native system transaction chain ID and source hash are required.");
        if (executionManager is not null && transaction.To != executionManager)
            throw new RlpReaderException("Native system transaction destination or value is invalid.");
        if (transaction.GasLimit > EezChainRules.RollupXSystemTxGasCap)
            throw new RlpReaderException("Native system transaction exceeds its gas cap.");
    }

    private static void ReadPayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source)
        where TCanonicalChecks : struct, IFlag
    {
        transaction.ChainId = decoderContext.DecodeULong<TCanonicalChecks>();
        transaction.ExtensionData = decoderContext.DecodeKeccak();
        transaction.GasLimit = decoderContext.DecodeULong<TCanonicalChecks>();
        transaction.To = decoderContext.DecodeAddress();
        transaction.Value = decoderContext.DecodeUInt256<TCanonicalChecks>();
        ValidateEnvelope(transaction, null);
        transaction.Data = decoderContext.DecodeByteArrayMemory<TCanonicalChecks>(source, DataRlpLimit);
        transaction.SenderAddress = Address.SystemUser;
        transaction.Nonce = 0;
        transaction.GasPrice = 0;
        transaction.DecodedMaxFeePerGas = 0;
        transaction.Signature = null;
    }

    private readonly struct Payload : ITxPayloadDecoder
    {
        public static void DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            ReadPayload<TCanonicalChecks>(transaction, ref decoderContext, source);

        public static void DecodeTrailing<TCanonicalChecks>(Transaction transaction, ref RlpReader decoderContext, RlpBehaviors rlpBehaviors)
            where TCanonicalChecks : struct, IFlag =>
            throw new RlpReaderException("Native system transaction carries unexpected trailing fields.");
    }
}
