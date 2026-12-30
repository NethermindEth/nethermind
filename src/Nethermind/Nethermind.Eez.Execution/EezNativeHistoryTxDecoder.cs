// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Eez.Execution;

internal sealed class EezNativeHistoryTxDecoder : BaseTxDecoder
{
    internal EezNativeHistoryTxDecoder() : base((TxType)NativeHistoryEnvelope.Type) { }

    public override void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader decoderContext, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        transaction = new NativeHistoryTransaction(NativeHistoryEnvelope.Decode(transactionSequence));
        decoderContext.SkipItem();
        decoderContext.CheckEnd();
        if ((rlpBehaviors & RlpBehaviors.ExcludeHashes) == 0)
            CalculateHash(transaction, transactionSequence, source);
    }

    public override void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
        bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0)
    {
        NativeHistoryEnvelope envelope = GetEnvelope(transaction, forSigning);
        StartTypedTransaction(ref writer, Type, Rlp.LengthOfSequence(envelope.PayloadLength), rlpBehaviors);
        envelope.EncodePayload(ref writer);
    }

    public override int GetLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning = false,
        bool isEip155Enabled = false, ulong chainId = 0)
    {
        NativeHistoryEnvelope envelope = GetEnvelope(transaction, forSigning);
        return GetTypedTransactionLength(Rlp.LengthOfSequence(envelope.PayloadLength), rlpBehaviors);
    }

    private static NativeHistoryEnvelope GetEnvelope(Transaction transaction, bool forSigning) =>
        !forSigning && transaction is NativeHistoryTransaction history && history.HasWireFields
            ? history.Envelope
            : throw new RlpReaderException("A dedicated history envelope is required and cannot be signed.");
}
