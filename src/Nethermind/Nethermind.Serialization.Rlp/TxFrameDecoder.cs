// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
    private static readonly RlpLimit _claimRlpLimit = RlpLimit.For<TxFrame>(TxFrame.ClaimLength, nameof(TxFrame.Data));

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
        // The zkVM guest's input carries every proof inline, so an elided frame never reaches it.
        if (!ZkEvmFlag.IsActive && fields.IsNextSequence)
        {
            TxFrame elided = DecodeElided<TCanonicalChecks>(ref fields, source, (FrameMode)mode, (FrameFlags)flags, target, executionGasLimit, stateGasLimit, value);
            reader.ExitSequence(in fields, itemLength, rlpBehaviors);
            return elided;
        }

        ReadOnlyMemory<byte> data = fields.DecodeByteArrayMemory<TCanonicalChecks>(source, _dataRlpLimit);

        reader.ExitSequence(in fields, itemLength, rlpBehaviors);

        // Unchecked on purpose: an out-of-range mode or a reserved flag bit from a peer is rejected by
        // FrameTxValidation.IsWellFormed, not here, so the decode stays a pure structural read.
        return new TxFrame((FrameMode)mode, (FrameFlags)flags, target, executionGasLimit, stateGasLimit, value, data);
    }

    /// <summary>Reads a proof frame's elided data, <c>[claim, len(proof)]</c> or, with <see cref="FrameFlags.ProofCommit"/>,
    /// <c>[claim, len(proof), keccak(proof)]</c>.</summary>
    /// <remarks>Only the form the encoder writes is accepted, so a frame has one elided encoding: the claim is the whole
    /// data when it is shorter than <see cref="TxFrame.ClaimLength"/>, leaving no proof.</remarks>
    private static TxFrame DecodeElided<TCanonicalChecks>(ref RlpReader fields, Memory<byte> source, FrameMode mode, FrameFlags flags,
        Address? target, ulong executionGasLimit, ulong stateGasLimit, UInt256 value)
        where TCanonicalChecks : struct, IFlag
    {
        if (mode != FrameMode.Proof) ThrowMalformedElidedData("only a PROOF frame may carry elided data");

        RlpReader elided = fields.EnterSequence<TCanonicalChecks>(out int elidedLength);
        ReadOnlyMemory<byte> claim = elided.DecodeByteArrayMemory<TCanonicalChecks>(source, _claimRlpLimit);
        ulong proofLength = elided.DecodeULong<TCanonicalChecks>();
        if (proofLength > (ulong)(_dataRlpLimit.Limit - TxFrame.ClaimLength)) ThrowMalformedElidedData("elided proof exceeds the frame data limit");
        if (proofLength != 0 && claim.Length != TxFrame.ClaimLength) ThrowMalformedElidedData("elided proof must follow a 64-byte claim");

        ValueHash256? digest = null;
        if ((flags & FrameFlags.ProofCommit) != 0)
        {
            if (!elided.HasNext) ThrowMalformedElidedData("a committed proof must carry its digest");
            digest = elided.DecodeValueKeccakNonNull();
        }

        fields.ExitSequence(in elided, elidedLength);
        return TxFrame.CreateStripped(FrameMode.Proof, flags, target, executionGasLimit, stateGasLimit, value, claim, (int)proofLength, digest);
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowMalformedElidedData(string reason) => throw new RlpReaderException($"Malformed elided {nameof(TxFrame)} data: {reason}");

    public override void Encode(ref RlpWriter writer, TxFrame item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
        Encode(ref writer, item, FrameProofForm.Inline);

    /// <param name="form">How a proof frame's proof is written.</param>
    /// <exception cref="InvalidOperationException">The frame's proof is elided and <paramref name="form"/> writes it inline.</exception>
    // A root of its own, so that the writes of each frame keep their inline budget.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Encode(ref RlpWriter writer, TxFrame item, FrameProofForm form)
    {
        bool elide = IsElided(item, form);
        RlpSequence sequence = writer.StartSequence(GetContentLength(item, elide));
        writer.Encode((ulong)item.Mode);
        writer.Encode((ulong)item.Flags);
        writer.Encode(item.Target);
        RlpSequence limits = writer.StartSequence(GetLimitsContentLength(item));
        writer.Encode(item.ExecutionGasLimit);
        writer.Encode(item.StateGasLimit);
        writer.EndSequence(limits);
        writer.Encode(item.Value);
        if (elide)
        {
            RlpSequence elided = writer.StartSequence(GetElidedDataContentLength(item));
            writer.Encode(GetClaim(item).Span);
            writer.Encode((ulong)item.ProofLength);
            if (IsCommitted(item))
            {
                writer.Encode(GetProofDigest(item).Bytes);
            }

            writer.EndSequence(elided);
        }
        else
        {
            writer.Encode(item.Data);
        }

        writer.EndSequence(sequence);
    }

    /// <param name="form">See <see cref="Encode(ref RlpWriter, TxFrame, FrameProofForm)"/>.</param>
    public void EncodeArray(ref RlpWriter writer, TxFrame[]? items, FrameProofForm form = FrameProofForm.Inline)
    {
        if (items is null)
        {
            writer.EncodeNullObject();
            return;
        }

        RlpSequence sequence = writer.StartSequence(GetArrayContentLength(items, form));
        for (int i = 0; i < items.Length; i++)
        {
            Encode(ref writer, items[i], form);
        }

        writer.EndSequence(sequence);
    }

    public override int GetLength(TxFrame item, RlpBehaviors rlpBehaviors) => Rlp.LengthOfSequence(GetContentLength(item, IsElided(item, FrameProofForm.Inline)));

    /// <param name="form">See <see cref="Encode(ref RlpWriter, TxFrame, FrameProofForm)"/>.</param>
    public int GetArrayLength(TxFrame[]? items, FrameProofForm form = FrameProofForm.Inline) => items is null ? 1 : Rlp.LengthOfSequence(GetArrayContentLength(items, form));

    private static int GetArrayContentLength(TxFrame[] items, FrameProofForm form)
    {
        int length = 0;
        for (int i = 0; i < items.Length; i++)
        {
            length += Rlp.LengthOfSequence(GetContentLength(items[i], IsElided(items[i], form)));
        }

        return length;
    }

    private static bool IsElided(TxFrame item, FrameProofForm form)
    {
        bool elide = form switch
        {
            FrameProofForm.Elided => item.IsProof,
            FrameProofForm.Segregated => item.IsProofSegregated,
            _ => false,
        };

        if (!elide && item.IsProofStripped) ThrowProofNotAvailable();
        return elide;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowProofNotAvailable() =>
        throw new InvalidOperationException($"The elided proof of a {nameof(TxFrame)} is not available to encode inline.");

    private static ReadOnlyMemory<byte> GetClaim(TxFrame item) =>
        item.IsProofStripped ? item.Data : item.Data[..(item.Data.Length - item.Proof.Length)];

    private static ValueHash256 GetProofDigest(TxFrame item) =>
        item.StrippedProofDigest ?? ValueKeccak.Compute(item.Proof.Span);

    private static int GetContentLength(TxFrame item, bool elideProof) =>
        Rlp.LengthOf((ulong)item.Mode)
        + Rlp.LengthOf((ulong)item.Flags)
        + Rlp.LengthOf(item.Target)
        + Rlp.LengthOfSequence(GetLimitsContentLength(item))
        + Rlp.LengthOf(item.Value)
        + (elideProof ? Rlp.LengthOfSequence(GetElidedDataContentLength(item)) : Rlp.LengthOf(item.Data));

    private static int GetElidedDataContentLength(TxFrame item) =>
        Rlp.LengthOf(GetClaim(item).Span)
        + Rlp.LengthOf((ulong)item.ProofLength)
        + (IsCommitted(item) ? Rlp.LengthOfKeccakRlp : 0);

    private static bool IsCommitted(TxFrame item) => (item.Flags & FrameFlags.ProofCommit) != 0;

    private static int GetLimitsContentLength(TxFrame item) =>
        Rlp.LengthOf(item.ExecutionGasLimit) + Rlp.LengthOf(item.StateGasLimit);
}

/// <summary>How <see cref="TxFrameDecoder"/> writes an EIP-8141 proof frame's proof.</summary>
public enum FrameProofForm
{
    /// <summary>Every proof inline, in its frame's full <c>data</c>.</summary>
    Inline,

    /// <summary>The form a block carries and the transaction id hashes: the proof of a proof frame without
    /// <c>PROOF_READ_FLAG</c> elided, and a readable proof inline.</summary>
    /// <remarks>An elided proof travels in the pooled wrapper or in the block's <c>dependency_proof</c>.</remarks>
    Segregated,

    /// <summary>Every proof elided, the form <c>compute_sig_hash</c> hashes.</summary>
    Elided,
}
