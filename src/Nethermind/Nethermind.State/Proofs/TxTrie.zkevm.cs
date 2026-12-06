// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.State.Proofs;

public sealed partial class TxTrie
{
    internal static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, bool canBeParallel) =>
        CalculateRoot(transactions, new TransactionEncoder(_txDecoder), canBeParallel);

    private static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, TransactionEncoder encoder, bool canBeParallel) =>
        new IndexedTrieRoot.Calculator<Transaction, TransactionEncoder>(transactions, encoder).Calculate(canBeParallel: false);
}
