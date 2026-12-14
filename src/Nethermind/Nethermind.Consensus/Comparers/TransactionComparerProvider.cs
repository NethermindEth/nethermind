// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.TxPool.Comparison;

namespace Nethermind.Consensus.Comparers
{
    public class TransactionComparerProvider(ISpecProvider specProvider, IBlockFinder blockFinder)
        : ITransactionComparerProvider
    {
        // we're caching default comparer
        private IComparer<MempoolTransaction>? _defaultComparer = null;

        public IComparer<MempoolTransaction> GetDefaultComparer() =>
            _defaultComparer ??= new GasPriceTxComparer(blockFinder, specProvider)
                .ThenBy(CompareTxByTimestamp.Instance.ForMempool())
                .ThenBy(CompareTxByPoolIndex.Instance)
                .ThenBy(CompareTxByGasLimit.Instance.ForMempool());

        public IComparer<MempoolTransaction> GetDefaultProducerComparer(BlockPreparationContext blockPreparationContext) =>
            new ProducerComparer(blockPreparationContext.BaseFee, specProvider.GetSpecFor1559(blockPreparationContext.BlockNumber).IsEip1559Enabled);
    }

    internal sealed record ProducerComparer(UInt256 BaseFee, bool Eip1559Enabled, bool IncludeHash = false) : IComparer<MempoolTransaction>
    {
        public ulong GetHeapPrice(MempoolTransaction tx)
        {
            UInt256 price = Eip1559Enabled ? tx.Transaction.CalculateEffectiveGasPrice(true, BaseFee) : tx.GasPrice;
            return price.IsUint64 ? price.u0 : ulong.MaxValue;
        }

        public int Compare(MempoolTransaction? x, MempoolTransaction? y)
        {
            int price = GasPriceTxComparerHelper.Compare(x?.Transaction, y?.Transaction, BaseFee, Eip1559Enabled);
            if (price != 0 || ReferenceEquals(x, y)) return price;
            return CompareAfterGasPrice(x!, y!);
        }

        internal int CompareAfterGasPrice(MempoolTransaction x, MempoolTransaction y)
        {
            int order = BlobTxPriorityComparer.Instance.Compare(x.Transaction, y.Transaction);
            if (order == 0) order = x.Timestamp.CompareTo(y.Timestamp);
            if (order == 0) order = x.PoolIndex.CompareTo(y.PoolIndex);
            if (order == 0) order = x.GasLimit.CompareTo(y.GasLimit);
            return order == 0 && IncludeHash ? ByHashTxComparer.Instance.Compare(x.Transaction, y.Transaction) : order;
        }
    }
}
