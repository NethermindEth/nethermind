// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Serialization.Rlp;

/// <summary>The identity of a frame transaction, chosen per fork: under EIP-8288 the provisional
/// <c>keccak(tx_type || rlp(tx))</c> with every aggregatable proof frame stripped, otherwise the EIP-8141
/// <see cref="FrameTxHash"/>.</summary>
/// <remarks>The single place the frame transaction hash is chosen; an SSZ <c>hash_tree_root</c> (EIP-8526) would replace it
/// here. The zkEVM guest verifies no aggregate, so it always hashes the encoding.</remarks>
public static class FrameTxId
{
    private const int MaxStackLength = 512;
    private const RlpBehaviors Behaviors = RlpBehaviors.SkipTypedWrapping;

    /// <summary>Whether transactions under <paramref name="spec"/> take the stable identity.</summary>
    public static bool AppliesTo(IReleaseSpec spec) => !ZkEvmFlag.IsActive && spec.IsEip8288Enabled;

    /// <summary>Whether the transactions of the block of <paramref name="header"/> take it: its fork commits to
    /// <c>block_deps_hash</c>.</summary>
    public static bool AppliesTo(BlockHeader header) => !ZkEvmFlag.IsActive && header.BlockDepsHash is not null;

    /// <summary>The identity of <paramref name="transaction"/>, the stable one when <paramref name="stable"/>.</summary>
    /// <remarks>A transaction with a stripped proof exists only under EIP-8288, so it always takes the stable one.</remarks>
    [SkipLocalsInit]
    public static Hash256 Compute(Transaction transaction, bool stable = false)
    {
        if (!IsStable(transaction, stable)) return FrameTxHash.Compute(transaction);

        const FrameElision elision = FrameElision.Aggregatable;
        int length = FrameTxDecoder.GetTransactionLength(transaction, Behaviors, elision);
        if (length <= MaxStackLength)
        {
            Span<byte> buffer = stackalloc byte[MaxStackLength];
            return EncodeAndHash(transaction, elision, buffer[..length]);
        }

        using ArrayPoolSpan<byte> pooled = new(length);
        return EncodeAndHash(transaction, elision, pooled);
    }

    private static Hash256 EncodeAndHash(Transaction transaction, FrameElision elision, Span<byte> buffer)
    {
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        FrameTxDecoder.EncodeTransaction(transaction, ref writer, Behaviors, elision);
        Rlp.CheckLength(in writer, buffer.Length);
        return new Hash256(ValueKeccak.Compute(buffer));
    }

    /// <summary>The identity of the frame transaction encoded as <paramref name="typedEncoding"/>,
    /// <c>FRAME_TX_TYPE || rlp(tx)</c>.</summary>
    public static ValueHash256 Compute(ReadOnlySpan<byte> typedEncoding, bool stable, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(typedEncoding);
        Transaction transaction = TxDecoder.Instance.Decode(ref reader, rlpBehaviors | RlpBehaviors.SkipTypedWrapping | RlpBehaviors.AllowUnsigned)
            ?? throw new RlpReaderException("Transaction decoding returned null.");
        if (stable) Assign(transaction, stable);
        return transaction.Hash!.ValueHash256;
    }

    /// <summary>Gives <paramref name="transaction"/> its identity under a fork where <paramref name="stable"/> says whether
    /// the stable one applies, when it differs from the hash of its encoding.</summary>
    public static void Assign(Transaction transaction, bool stable)
    {
        if (transaction.SupportsFrames && IsStable(transaction, stable) && Eip8288Dependencies.HasUnstrippedAggregatableFrame(transaction))
            transaction.Hash = Compute(transaction, stable);
    }

    /// <summary>Whether the identity of <paramref name="transaction"/> under <paramref name="spec"/> leaves out a proof, so
    /// copies that differ in that proof share it.</summary>
    public static bool OmitsAProof(Transaction transaction, IReleaseSpec spec)
    {
        if (!AppliesTo(spec)) return false;

        foreach (TxFrame frame in transaction.Frames ?? [])
        {
            if (Eip8288Dependencies.IsAggregatable(frame)) return true;
        }

        return false;
    }

    private static bool IsStable(Transaction transaction, bool stable) =>
        !ZkEvmFlag.IsActive && (stable || FrameTxValidation.HasStrippedProof(transaction));
}
