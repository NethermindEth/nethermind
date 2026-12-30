// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public class DroppedPendingTransactionsSubscription : Subscription
    {
        private readonly BroadcastHub<DroppedPendingTransactionsSubscription, TxEventArgs> _hub;
        private readonly Func<Hash256?, Task> _send;

        public DroppedPendingTransactionsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            ITxPool? txPool,
            ILogManager? logManager)
            : this(jsonRpcDuplexClient, txPool, logManager, null)
        {
        }

        internal DroppedPendingTransactionsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            ITxPool? txPool,
            ILogManager? logManager,
            BroadcastHub<DroppedPendingTransactionsSubscription, TxEventArgs>? hub)
            : base(jsonRpcDuplexClient, MaxQueuedEvents)
        {
            ArgumentNullException.ThrowIfNull(txPool);
            _hub = hub ?? CreateHub(txPool);
            _logger = logManager?.GetClassLogger<DroppedPendingTransactionsSubscription>() ?? throw new ArgumentNullException(nameof(logManager));

            _send = Send;
            _hub.Add(this);
            if (_logger.IsTrace) _logger.Trace($"DroppedPendingTransactions subscription {Id} will track DroppedPendingTransactions");
        }

        internal static BroadcastHub<DroppedPendingTransactionsSubscription, TxEventArgs> CreateHub(ITxPool? txPool) => new(
            handler => txPool!.EvictedPending += handler,
            handler => txPool!.EvictedPending -= handler,
            static (subscribers, e) =>
            {
                if (e.Transaction is not { } transaction) return;
                foreach (DroppedPendingTransactionsSubscription sub in subscribers) sub.ScheduleAction(sub._send, transaction.Hash);
            });

        private async Task Send(Hash256? hash)
        {
            using JsonRpcResult result = CreateSubscriptionMessage(hash!);
            await JsonRpcDuplexClient.SendJsonRpcResult(result);
            if (_logger.IsTrace)
                _logger.Trace(
                    $"DroppedPendingTransactions subscription {Id} printed hash of DroppedPendingTransaction.");
        }

        public override string Type => SubscriptionType.EthSubscription.DroppedPendingTransactions;

        public override void Dispose()
        {
            if (!_hub.Remove(this)) return;
            base.Dispose();
            if (_logger.IsTrace) _logger.Trace($"DroppedPendingTransactions subscription {Id} will no longer track DroppedPendingTransactions");
        }
    }
}
