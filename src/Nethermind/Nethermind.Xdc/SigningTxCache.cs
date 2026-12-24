// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Nethermind.Xdc;

public class SigningTxCache : ISigningTxCache
{
    private readonly IBlockTree _blockTree;
    private readonly ISpecProvider _specProvider;
    private readonly LruCache<Hash256, Transaction[]> _signingTxsCache = new(XdcConstants.BlockSignersCacheLimit, "XDC Signing Txs Cache");

    public SigningTxCache(IBlockTree blockTree, ISpecProvider specProvider)
    {
        _blockTree = blockTree;
        _specProvider = specProvider;
        _blockTree.NewHeadBlock += OnNewHeadBlock;
    }

    public Transaction[] GetSigningTransactions(Hash256 blockHash, ulong blockNumber, IXdcReleaseSpec spec) =>
        TryGetSigningTransactions(blockHash, blockNumber, spec, out Transaction[]? signingTxs)
            ? signingTxs
            : throw new InvalidOperationException($"Expected block {blockHash} at number {blockNumber} to exist in block tree.");

    /// <inheritdoc/>
    public bool TryGetSigningTransactions(Hash256 blockHash, ulong blockNumber, IXdcReleaseSpec spec, [NotNullWhen(true)] out Transaction[]? transactions)
    {
        if (_signingTxsCache.TryGet(blockHash, out transactions))
            return true;

        if (_blockTree.FindBlock(blockHash, blockNumber) is not { } block)
            return false;

        transactions = CacheSigningTransactions(blockHash, block, spec);
        return true;
    }

    public void SetSigningTransactions(Hash256 blockHash, Transaction[] transactions) => _signingTxsCache.Set(blockHash, transactions);

    private void OnNewHeadBlock(object? sender, BlockEventArgs e)
    {
        if (e.Block.Header is not XdcBlockHeader xdcHeader)
            return;

        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(xdcHeader);
        _ = CacheSigningTransactions(e.Block.Hash!, e.Block, spec!);
    }

    private Transaction[] CacheSigningTransactions(Hash256 blockHash, Block block, IXdcReleaseSpec spec)
    {
        Transaction[] cached = block.Transactions.Where(tx => tx.IsSigningTransaction(spec)).ToArray();
        _signingTxsCache.Set(blockHash, cached);
        return cached;
    }
}
