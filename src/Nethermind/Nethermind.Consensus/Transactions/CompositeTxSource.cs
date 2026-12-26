// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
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

        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false) =>
            payloadAttributes?.InclusionListTransactions is { Length: > 0 }
                ? new InclusionListCandidates(this, parent, targetBlock, gasLimit, payloadAttributes, filterSource)
                : Enumerate(parent, targetBlock, gasLimit, payloadAttributes, filterSource, null);

        internal sealed class InclusionListSelection
        {
            public bool ReadingList { get; set; }
            public HashSet<(AddressAsKey, ulong)>? Accepted { get; private set; }

            public void Record(Transaction tx)
            {
                if (ReadingList && tx.SenderAddress is { } sender && tx.NonceKeys is not { Length: > 0 })
                    (Accepted ??= []).Add((sender, tx.Nonce));
            }
        }

        // Only the production executor knows which inclusion-list entries were actually added.
        internal sealed class InclusionListCandidates(CompositeTxSource source, BlockHeader parent, BlockHeader targetBlock,
            ulong gasLimit, PayloadAttributes attributes, bool filterSource) : IEnumerable<MempoolTransaction>
        {
            public IEnumerable<MempoolTransaction> Enumerate(InclusionListSelection? selection) =>
                source.Enumerate(parent, targetBlock, gasLimit, attributes, filterSource, selection);

            public IEnumerator<MempoolTransaction> GetEnumerator() => Enumerate(null).GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private IEnumerable<MempoolTransaction> Enumerate(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit,
            PayloadAttributes? payloadAttributes, bool filterSource, InclusionListSelection? selection)
        {
            for (int i = 0; i < _transactionSources.Count; i++)
            {
                ITxSource source = _transactionSources[i];
                if (selection is not null) selection.ReadingList = source is IInclusionListTxSource;
                IEnumerable<MempoolTransaction> transactions = selection?.Accepted is { } accepted && source is TxPoolTxSource pool
                    ? pool.GetTransactions(parent, targetBlock, gasLimit, filterSource, null, accepted)
                    : source.GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource);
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
