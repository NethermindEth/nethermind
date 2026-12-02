// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
    internal Hash256 Root { get; }
    internal PayloadStatePrefetch? StatePrefetch { get; set; }

    internal PayloadTransactions(ReadOnlySpan<Transaction> transactions)
    {
        Encoded = new byte[transactions.Length][];
        for (int i = 0; i < Encoded.Length; i++)
            Encoded[i] = Rlp.Encode(transactions[i], RlpBehaviors.SkipTypedWrapping);
        Root = TxTrie.CalculateRoot(Encoded);
    }

    internal bool Matches(byte[][] transactions)
    {
        if (transactions.Length != Encoded.Length) return false;
        for (int i = 0; i < transactions.Length; i++)
            if (!Encoded[i].AsSpan().SequenceEqual(transactions[i])) return false;
        return true;
    }
}
