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
        // The zkEVM guest verifies no dependency proof, so it reads a stripped proof as malformed.
        bool isStripped = !ZkEvmFlag.IsActive && fields.IsNextSequence;
        int strippedProofLength = 0;
        ReadOnlyMemory<byte> data = isStripped
            ? DecodeStrippedData<TCanonicalChecks>(ref fields, source, out strippedProofLength)
            : fields.DecodeByteArrayMemory<TCanonicalChecks>(source, _dataRlpLimit);

        reader.ExitSequence(in fields, itemLength, rlpBehaviors);

        // Unchecked on purpose: an out-of-range mode or a reserved flag bit from a peer is rejected by
        // FrameTxValidation.IsWellFormed, not here, so the decode stays a pure structural read.
        if (!isStripped) return new((FrameMode)mode, (FrameFlags)flags, target, executionGasLimit, stateGasLimit, value, data);

        TxFrame frame = TxFrame.CreateStripped((FrameMode)mode, (FrameFlags)flags, target, executionGasLimit, stateGasLimit, value, data, strippedProofLength);
        if (!Eip8288Dependencies.IsAggregatable(frame)) ThrowNotStrippable();
        return frame;
    }

    /// <summary>Reads a stripped proof frame's <c>[claim, len(proof)]</c> into the claim and the proof's length.</summary>
    /// <remarks>Only a leanSPHINCS proof is stripped, so the length is that of its signature.</remarks>
    private static ReadOnlyMemory<byte> DecodeStrippedData<TCanonicalChecks>(ref RlpReader reader, Memory<byte> source, out int proofLength)
        where TCanonicalChecks : struct, IFlag
    {
        RlpReader elided = reader.EnterSequence<TCanonicalChecks>(out int elidedLength);
        ReadOnlyMemory<byte> claimMemory = elided.DecodeByteArrayMemory<TCanonicalChecks>(source, RlpLimit.L64);
        ReadOnlySpan<byte> claim = claimMemory.Span;
        ulong length = elided.DecodeULong<TCanonicalChecks>();
        // EIP-8288: the stripped claim keeps a proof frame's nonzero key, checked here so the frame's error comes first.
        if (claim.Length != TxFrame.ClaimLength || length != Eip8141Constants.LeanSphincsSignatureSize
            || claim[..ValueHash256.MemorySize].IndexOfAnyExcept((byte)0) < 0)
            ThrowNotStrippable();

        reader.ExitSequence(in elided, elidedLength);
        proofLength = (int)length;
        return claimMemory;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowNotStrippable() => throw new RlpReaderException(NotStrippable);

    public const string NotStrippable = "Only an aggregatable proof frame may be stripped to [claim, len(proof)]";

    public override void Encode(ref RlpWriter writer, TxFrame item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) =>
        Encode(ref writer, item, elideProof: false);

    /// <param name="elideProof">Writes a proof frame's data in the form EIP-8141 <c>compute_sig_hash</c> hashes:
    /// <c>[claim, len(proof)]</c>, or <c>[claim, len(proof), keccak(proof)]</c> for a committed proof.</param>
    // A root of its own, so that the writes of each frame keep their inline budget.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Encode(ref RlpWriter writer, TxFrame item, bool elideProof) =>
        Encode(ref writer, item, elideProof ? FrameElision.Proofs : FrameElision.None);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void Encode(ref RlpWriter writer, TxFrame item, FrameElision elision)
    {
        bool elide = Elides(item, elision);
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
            ReadOnlyMemory<byte> proof = item.Proof;
            RlpSequence elided = writer.StartSequence(GetElidedDataContentLength(item));
            writer.Encode(item.Data[..(item.Data.Length - proof.Length)]);
            writer.Encode((ulong)item.ProofLength);
            if (IsCommitted(item))
            {
                writer.Encode(ValueKeccak.Compute(proof.Span).Bytes);
            }

            writer.EndSequence(elided);
        }
        else
        {
            writer.Encode(item.Data);
        }

        writer.EndSequence(sequence);
    }

    /// <param name="elideProof">See <see cref="Encode(ref RlpWriter, TxFrame, bool)"/>.</param>
    public void EncodeArray(ref RlpWriter writer, TxFrame[]? items, bool elideProof = false) =>
        EncodeArray(ref writer, items, elideProof ? FrameElision.Proofs : FrameElision.None);

    internal void EncodeArray(ref RlpWriter writer, TxFrame[]? items, FrameElision elision)
    {
        if (items is null)
        {
            writer.EncodeNullObject();
            return;
        }

        RlpSequence sequence = writer.StartSequence(GetArrayContentLength(items, elision));
        for (int i = 0; i < items.Length; i++)
        {
            Encode(ref writer, items[i], elision);
        }

        writer.EndSequence(sequence);
    }

    public override int GetLength(TxFrame item, RlpBehaviors rlpBehaviors) => Rlp.LengthOfSequence(GetContentLength(item, elideProof: item.IsProofStripped));

    /// <param name="elideProof">See <see cref="Encode(ref RlpWriter, TxFrame, bool)"/>.</param>
    public int GetArrayLength(TxFrame[]? items, bool elideProof = false) => GetArrayLength(items, elideProof ? FrameElision.Proofs : FrameElision.None);

    internal int GetArrayLength(TxFrame[]? items, FrameElision elision) => items is null ? 1 : Rlp.LengthOfSequence(GetArrayContentLength(items, elision));

    private static int GetArrayContentLength(TxFrame[] items, FrameElision elision)
    {
        int length = 0;
        for (int i = 0; i < items.Length; i++)
        {
            length += Rlp.LengthOfSequence(GetContentLength(items[i], Elides(items[i], elision)));
        }

        return length;
    }

    private static int GetContentLength(TxFrame item, bool elideProof) =>
        Rlp.LengthOf((ulong)item.Mode)
        + Rlp.LengthOf((ulong)item.Flags)
        + Rlp.LengthOf(item.Target)
        + Rlp.LengthOfSequence(GetLimitsContentLength(item))
        + Rlp.LengthOf(item.Value)
        + (elideProof ? Rlp.LengthOfSequence(GetElidedDataContentLength(item)) : Rlp.LengthOf(item.Data));

    private static int GetElidedDataContentLength(TxFrame item) =>
        Rlp.LengthOf(item.Data.Span[..(item.Data.Length - item.Proof.Length)])
        + Rlp.LengthOf((ulong)item.ProofLength)
        + (IsCommitted(item) ? Rlp.LengthOfKeccakRlp : 0);

    /// <summary>Whether <paramref name="item"/>'s data is written in the elided form <c>[claim, len(proof), ...]</c>.</summary>
    private static bool Elides(TxFrame item, FrameElision elision) => item.IsProofStripped || elision switch
    {
        FrameElision.Proofs => item.IsProof,
        FrameElision.Aggregatable => !ZkEvmFlag.IsActive && Eip8288Dependencies.IsAggregatable(item),
        _ => false,
    };

    private static bool IsCommitted(TxFrame item) => (item.Flags & FrameFlags.ProofCommit) != 0;

    private static int GetLimitsContentLength(TxFrame item) =>
        Rlp.LengthOf(item.ExecutionGasLimit) + Rlp.LengthOf(item.StateGasLimit);
}

/// <summary>Which proof frames an encoding writes in the elided form <c>[claim, len(proof), ...]</c>; a stripped frame always is.</summary>
internal enum FrameElision
{
    None,
    /// <summary>EIP-8288 aggregatable proof frames, as the stable frame transaction identity hashes them.</summary>
    Aggregatable,
    /// <summary>Every proof frame, as EIP-8141 <c>compute_sig_hash</c> hashes them.</summary>
    Proofs,
}
