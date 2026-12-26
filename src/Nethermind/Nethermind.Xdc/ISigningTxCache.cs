// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

public interface ISigningTxCache
{
    Transaction[] GetSigningTransactions(Hash256 blockHash, ulong blockNumber, IXdcReleaseSpec spec);

    /// <summary>Gets the signing transactions of a block, from the cache or else from its body.</summary>
    /// <returns><see langword="false"/> when the block is not cached and its body is not available.</returns>
    bool TryGetSigningTransactions(Hash256 blockHash, ulong blockNumber, IXdcReleaseSpec spec, [NotNullWhen(true)] out Transaction[]? transactions);
    void SetSigningTransactions(Hash256 blockHash, Transaction[] transactions);
}
