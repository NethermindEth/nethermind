// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public class NewPendingTransactionsSubscription : Subscription
    {
        private readonly BroadcastHub<NewPendingTransactionsSubscription, TxEventArgs> _hub;
        private readonly PendingTransactionPayloadCache _payloads;
        private readonly bool _includeTransactions;
        private readonly Func<MempoolTransaction, Task> _sendTransaction;
        private readonly Func<Hash256?, Task> _sendHash;

        [ConstructorWithSideEffect]
        public NewPendingTransactionsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            ITxPool? txPool,
            ISpecProvider? specProvider,
            IBlockFinder blockFinder,
            ulong secondsPerSlot,
            ILogManager? logManager,
            TransactionsOption? options = null)
            : this(jsonRpcDuplexClient, txPool, new PendingTransactionPayloadCache(specProvider ?? throw new ArgumentNullException(nameof(specProvider)), blockFinder, secondsPerSlot), logManager, options)
        {
        }

        [ConstructorWithSideEffect]
        internal NewPendingTransactionsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            ITxPool? txPool,
            PendingTransactionPayloadCache payloads,
            ILogManager? logManager,
            TransactionsOption? options = null,
            BroadcastHub<NewPendingTransactionsSubscription, TxEventArgs>? hub = null)
            : base(jsonRpcDuplexClient, MaxQueuedEvents)
        {
            ArgumentNullException.ThrowIfNull(txPool);
            _hub = hub ?? CreateHub(txPool);
            _payloads = payloads;
            _logger = logManager?.GetClassLogger<NewPendingTransactionsSubscription>() ?? throw new ArgumentNullException(nameof(logManager));
            _includeTransactions = options?.IncludeTransactions ?? false;
            if (_includeTransactions) _payloads.AddSubscriber();
            _sendTransaction = SendTransaction;
            _sendHash = SendHash;

            _hub.Add(this);
            if (_logger.IsTrace) _logger.Trace($"NewPendingTransactions subscription {Id} will track NewPendingTransactions");
        }

        /// <remarks>Hash-only subscribers queue just the hash so a slow client cannot retain transaction calldata or blob sidecars.</remarks>
        internal static BroadcastHub<NewPendingTransactionsSubscription, TxEventArgs> CreateHub(ITxPool? txPool) => new(
            handler => txPool!.NewPending += handler,
            handler => txPool!.NewPending -= handler,
            static (subscribers, e) =>
            {
                if (e.Transaction is not { } transaction) return;
                MempoolTransaction? full = null;
                foreach (NewPendingTransactionsSubscription sub in subscribers)
                {
                    if (sub._includeTransactions) sub.ScheduleAction(sub._sendTransaction, full ??= new(transaction, e.NetworkWrapper));
                    else sub.ScheduleAction(sub._sendHash, transaction.Hash);
                }
            });

        private Task SendTransaction(MempoolTransaction transaction) => Send(CreateSubscriptionMessage(_payloads.Get(transaction)));

        private Task SendHash(Hash256? hash) => Send(CreateSubscriptionMessage(hash!));

        private async Task Send(JsonRpcResult message)
        {
            using JsonRpcResult result = message;
            await JsonRpcDuplexClient.SendJsonRpcResult(result);
            if (_logger.IsTrace) _logger.Trace($"NewPendingTransactions subscription {Id} printed hash of NewPendingTransaction.");
        }

        public override string Type => SubscriptionType.EthSubscription.NewPendingTransactions;

        public override void Dispose()
        {
            if (!_hub.Remove(this)) return;
            if (_includeTransactions) _payloads.RemoveSubscriber();
            base.Dispose();
            if (_logger.IsTrace) _logger.Trace($"NewPendingTransactions subscription {Id} will no longer track NewPendingTransactions");
        }
    }
}
