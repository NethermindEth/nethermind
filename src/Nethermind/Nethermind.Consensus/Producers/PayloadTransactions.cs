// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;

namespace Nethermind.Consensus.Producers;

/// <summary>The exact transaction bytes committed by a local candidate.</summary>
internal sealed class PayloadTransactions
{
    // The direct response writer borrows these buffers. Mutable payload DTOs get their own copies.
    internal byte[][] Encoded { get; }
    private readonly ValueHash256 _root;
    internal Hash256 Root => new(_root);
    internal PayloadAttributes.WithdrawalCommitment? Withdrawals { get; init; }
    internal PayloadStatePrefetch? StatePrefetch { get; set; }
    internal PayloadBlockAccessList? AccessList { get; set; }

    internal PayloadTransactions(ReadOnlySpan<Transaction> transactions, ReadOnlySpan<BlockBuildingSession.Entry> checkpoints = default)
    {
        Encoded = new byte[transactions.Length][];
        int i = 0;
        for (; i < Math.Min(transactions.Length, checkpoints.Length) && checkpoints[i].MatchesPayload(transactions[i]); i++)
            Encoded[i] = checkpoints[i].Encoded ??= Encode(transactions[i]);
        for (; i < Encoded.Length; i++)
            Encoded[i] = Encode(transactions[i]);
        _root = TxTrie.CalculateRoot(Encoded, transactions);

        static byte[] Encode(Transaction tx) => Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping);
    }

    internal bool Matches(byte[][] transactions)
    {
        if (transactions.Length != Encoded.Length) return false;
        for (int i = 0; i < transactions.Length; i++)
            if (!Encoded[i].AsSpan().SequenceEqual(transactions[i])) return false;
        return true;
    }
}
