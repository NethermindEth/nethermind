// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>
/// Decodes the EIP-8141 frame tuple <c>[mode, flags, target, limits, value, data]</c>, where
/// <c>limits = [execution, state]</c>.
/// An empty target byte string decodes to null (resolves to the transaction sender).
/// </summary>
public sealed class TxFrameDecoder : RlpDecoder<TxFrame>
{
    public static readonly TxFrameDecoder Instance = new();

    // EIP8141-DEVIATION: the spec bounds frame data only through gas, which is charged after
    // decoding; this mirrors the base tx data cap to guard the allocation.
    private static readonly RlpLimit _dataRlpLimit = RlpLimit.For<TxFrame>((int)30.MiB, nameof(TxFrame.Data));

    protected override TxFrame DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
        => rlpBehaviors.IsTrustedInput()
            ? Decode<OffFlag>(ref reader, Memory<byte>.Empty, rlpBehaviors)
            : Decode<OnFlag>(ref reader, Memory<byte>.Empty, rlpBehaviors);

    /// <param name="source">The memory that holds the bytes of <paramref name="reader"/>, so that the data refers to it; empty to copy it.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static TxFrame Decode<TCanonicalChecks>(ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors)
        where TCanonicalChecks : struct, IFlag
    {
        RlpReader fields = reader.EnterSequence<TCanonicalChecks>(out int itemLength);

        byte mode = fields.DecodeByte<TCanonicalChecks>();
        byte flags = fields.DecodeByte<TCanonicalChecks>();
        Address? target = fields.DecodeAddressOrNull();

        RlpReader limits = fields.EnterSequence<TCanonicalChecks>(out int limitsLength);
        ulong executionGasLimit = limits.DecodeULong<TCanonicalChecks>();
        ulong stateGasLimit = limits.DecodeULong<TCanonicalChecks>();
        fields.ExitSequence(in limits, limitsLength);

        UInt256 value = fields.DecodeUInt256<TCanonicalChecks>();
        ReadOnlyMemory<byte> data = fields.DecodeByteArrayMemory<TCanonicalChecks>(source, _dataRlpLimit);

        reader.ExitSequence(in fields, itemLength, rlpBehaviors);

        // Unchecked on purpose: an out-of-range mode or a reserved flag bit from a peer is rejected by
        // FrameTxValidation.IsWellFormed, not here, so the decode stays a pure structural read.
        return new TxFrame((FrameMode)mode, (FrameFlags)flags, target, executionGasLimit, stateGasLimit, value, data);
    }

    // A root of its own, so that the writes of each frame keep their inline budget.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public override void Encode(ref RlpWriter writer, TxFrame item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
        Encode(ref writer, item, elideProof: false);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Encode(ref RlpWriter writer, TxFrame item, bool elideProof)
    {
        RlpSequence sequence = writer.StartSequence(GetContentLength(item, elideProof));
        writer.Encode((ulong)item.Mode);
        writer.Encode((ulong)item.Flags);
        writer.Encode(item.Target);
        RlpSequence limits = writer.StartSequence(GetLimitsContentLength(item));
        writer.Encode(item.ExecutionGasLimit);
        writer.Encode(item.StateGasLimit);
        writer.EndSequence(limits);
        writer.Encode(item.Value);
        if (ElidesProof(item, elideProof))
        {
            RlpSequence elided = writer.StartSequence(GetElidedDataContentLength(item));
            writer.Encode(item.Data.Span[..FrameTxValidation.ProofClaimLength]);
            writer.Encode((ulong)(item.Data.Length - FrameTxValidation.ProofClaimLength));
            if (CommitsToProof(item))
            {
                writer.Encode(ValueKeccak.Compute(item.Data.Span[FrameTxValidation.ProofClaimLength..]).Bytes);
            }

            writer.EndSequence(elided);
        }
        else
        {
            writer.Encode(item.Data);
        }

        writer.EndSequence(sequence);
    }

    public void EncodeArray(ref RlpWriter writer, TxFrame[]? items) => EncodeArray(ref writer, items, elideProofs: false);

    /// <param name="elideProofs">Replaces the proof of every PROOF frame by its byte length, as the canonical
    /// signature hash commits to it.</param>
    public void EncodeArray(ref RlpWriter writer, TxFrame[]? items, bool elideProofs)
    {
        if (items is null)
        {
            writer.EncodeNullObject();
            return;
        }

        RlpSequence sequence = writer.StartSequence(GetArrayContentLength(items, elideProofs));
        for (int i = 0; i < items.Length; i++)
        {
            Encode(ref writer, items[i], elideProofs);
        }

        writer.EndSequence(sequence);
    }

    public override int GetLength(TxFrame item, RlpBehaviors rlpBehaviors) => Rlp.LengthOfSequence(GetContentLength(item, elideProof: false));

    public int GetArrayLength(TxFrame[]? items) => GetArrayLength(items, elideProofs: false);

    public int GetArrayLength(TxFrame[]? items, bool elideProofs) =>
        items is null ? 1 : Rlp.LengthOfSequence(GetArrayContentLength(items, elideProofs));

    private static int GetArrayContentLength(TxFrame[] items, bool elideProofs)
    {
        int length = 0;
        for (int i = 0; i < items.Length; i++)
        {
            length += Rlp.LengthOfSequence(GetContentLength(items[i], elideProofs));
        }

        return length;
    }

    private static bool ElidesProof(TxFrame item, bool elideProof) =>
        elideProof && item.Mode == FrameMode.Proof && item.Data.Length >= FrameTxValidation.ProofClaimLength;

    private static bool CommitsToProof(TxFrame item) => (item.Flags & FrameFlags.ProofCommit) != 0;

    private static int GetElidedDataContentLength(TxFrame item) =>
        Rlp.LengthOf(item.Data.Span[..FrameTxValidation.ProofClaimLength])
        + Rlp.LengthOf((ulong)(item.Data.Length - FrameTxValidation.ProofClaimLength))
        + (CommitsToProof(item) ? Rlp.LengthOfKeccakRlp : 0);

    private static int GetContentLength(TxFrame item, bool elideProof) =>
        Rlp.LengthOf((ulong)item.Mode)
        + Rlp.LengthOf((ulong)item.Flags)
        + Rlp.LengthOf(item.Target)
        + Rlp.LengthOfSequence(GetLimitsContentLength(item))
        + Rlp.LengthOf(item.Value)
        + (ElidesProof(item, elideProof) ? Rlp.LengthOfSequence(GetElidedDataContentLength(item)) : Rlp.LengthOf(item.Data));

    private static int GetLimitsContentLength(TxFrame item) =>
        Rlp.LengthOf(item.ExecutionGasLimit) + Rlp.LengthOf(item.StateGasLimit);
}
