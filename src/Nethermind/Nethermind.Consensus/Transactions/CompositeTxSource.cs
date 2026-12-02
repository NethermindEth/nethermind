// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Consensus.Producers;
using Nethermind.Core;

namespace Nethermind.Consensus.Transactions
{
    public class CompositeTxSource : ITxSource
    {
        private readonly List<ITxSource> _transactionSources;

        public bool SupportsBlobs { get; }

        internal TxPoolTxSource? StandardPoolWithoutInclusionList
        {
            get
            {
                if (GetType() != typeof(CompositeTxSource) || _transactionSources is not [.., TxPoolTxSource pool]) return null;
                for (int i = 0; i < _transactionSources.Count - 1; i++)
                {
                    if (_transactionSources[i].GetType() != typeof(InclusionListTxSource)) return null;
                }
                return pool;
            }
        }

        public CompositeTxSource(params ITxSource[] transactionSources)
        {
            _transactionSources = transactionSources?.ToList() ?? throw new ArgumentNullException(nameof(transactionSources));
            SupportsBlobs = _transactionSources.Any(s => s.SupportsBlobs);
        }

        public void Then(ITxSource txSource) => _transactionSources.Add(txSource);

        public void First(ITxSource txSource) => _transactionSources.Insert(0, txSource);

        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
        {
            for (int i = 0; i < _transactionSources.Count; i++)
            {
                IEnumerable<MempoolTransaction> transactions = _transactionSources[i].GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource);
                foreach (MempoolTransaction tx in transactions)
                {
                    yield return tx;
                }
            }
        }

        public override string ToString()
            => $"{nameof(CompositeTxSource)} [ {(string.Join(", ", _transactionSources.Cast<object>()))} ]";
    }
}
