// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>The identity of a frame transaction: under EIP-8288, the provisional <c>keccak(tx_type || rlp(tx))</c> with
/// every aggregatable proof frame stripped, as a block may carry it; otherwise the ordinary hash of its encoding.</summary>
/// <remarks>
/// Stable whether or not a block strips the transaction's proofs, and the ordinary hash of a transaction with nothing to
/// strip. Every use of the identity goes through this class, which an SSZ <c>hash_tree_root</c> (EIP-8526) is expected
/// to replace.
/// </remarks>
public static class FrameTxId
{
    /// <summary>Whether the identity leaves aggregatable proofs out, as EIP-8288 requires.</summary>
    /// <remarks>
    /// Process-wide, set at startup when the chain schedules EIP-8288 and before any frame transaction is decoded. Off,
    /// every frame transaction keeps the EIP-8141 hash of its encoding. Always off in the zkEVM guest, which verifies no
    /// aggregate, so its compiler folds every branch on it.
    /// </remarks>
    public static bool IsEnabled
    {
        get => !ZkEvmFlag.IsActive && _isEnabled;
        set
        {
            if (value && ZkEvmFlag.IsActive) throw new NotSupportedException("The EIP-8288 transaction identity is not built into the zkEVM guest.");
            _isEnabled = value;
        }
    }

    private static bool _isEnabled;

    /// <summary>The identity of <paramref name="transaction"/>.</summary>
    public static Hash256 Compute(Transaction transaction) =>
        TxDecoder.Instance.ComputeHash(IsEnabled ? Eip8288Dependencies.Strip(transaction) : transaction, RlpBehaviors.SkipTypedWrapping);

    /// <summary>The identity of the frame transaction encoded as <paramref name="typedEncoding"/>,
    /// <c>FRAME_TX_TYPE || rlp(tx)</c>.</summary>
    public static ValueHash256 Compute(ReadOnlySpan<byte> typedEncoding, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        if (!IsEnabled) return ValueKeccak.Compute(typedEncoding);

        RlpReader reader = new(typedEncoding);
        Transaction? transaction = TxDecoder.Instance.Decode(ref reader, rlpBehaviors | RlpBehaviors.SkipTypedWrapping | RlpBehaviors.AllowUnsigned);
        return transaction?.Hash?.ValueHash256 ?? throw new RlpReaderException("Transaction decoding returned null.");
    }

    /// <summary>Sets the identity of a decoded <paramref name="transaction"/> when it differs from the hash of its encoding.</summary>
    internal static void Assign(Transaction transaction)
    {
        if (IsEnabled && Eip8288Dependencies.HasStrippableFrame(transaction)) transaction.Hash = Compute(transaction);
    }

    /// <summary>Whether the identity of <paramref name="transaction"/> leaves out a proof, stripped or not, so copies
    /// that differ in that proof share it.</summary>
    public static bool OmitsAProof(Transaction transaction)
    {
        if (!IsEnabled) return false;

        foreach (TxFrame frame in transaction.Frames ?? [])
        {
            if (Eip8288Dependencies.IsAggregatable(frame)) return true;
        }

        return false;
    }
}
