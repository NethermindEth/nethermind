// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.State.Proofs;

namespace Nethermind.Consensus.Validators;

/// <summary>Caches the roots of one body while matching it to a batch of headers.</summary>
public struct BlockBodyValidationCache
{
    private Hash256? _txRoot;
    private Hash256? _unclesHash;
    private Hash256? _withdrawalsRoot;

    public Hash256 GetTxRoot(BlockBody body) => _txRoot ??= TxTrie.CalculateRoot(body.Transactions);

    internal Hash256 GetUnclesHash(BlockBody body) => _unclesHash ??= UnclesHash.Calculate(body.Uncles);

    internal Hash256? GetWithdrawalsRoot(BlockBody body) =>
        body.Withdrawals is null ? null : _withdrawalsRoot ??= WithdrawalTrie.CalculateRoot(body.Withdrawals);
}
