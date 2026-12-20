// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Facade.Eth;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public class SyncingSubscription : Subscription
    {
        private readonly Hub _hub;
        private readonly Func<Status, Task> _send;
        private bool _lastIsSyncing;

        public SyncingSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IBlockTree? blockTree,
            IEthSyncingInfo ethSyncingInfo,
            ILogManager? logManager)
            : this(jsonRpcDuplexClient, blockTree, ethSyncingInfo, logManager, null)
        {
        }

        internal SyncingSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IBlockTree? blockTree,
            IEthSyncingInfo ethSyncingInfo,
            ILogManager? logManager,
            Hub? hub)
            : base(jsonRpcDuplexClient, MaxQueuedBlocks)
        {
            ArgumentNullException.ThrowIfNull(blockTree);
            ArgumentNullException.ThrowIfNull(ethSyncingInfo);
            _logger = logManager?.GetClassLogger<SyncingSubscription>() ?? throw new ArgumentNullException(nameof(logManager));
            _hub = hub ?? new(blockTree, ethSyncingInfo);
            _send = Send;
            _lastIsSyncing = ethSyncingInfo.IsSyncing();
            _hub.Add(this);
        }

        private sealed record Status(SyncingResult Result);

        internal sealed class Hub(IBlockTree? blockTree, IEthSyncingInfo info) : SubscriptionHub<SyncingSubscription, SyncingSubscription[]>
        {
            private readonly Lock _lock = new();
            private bool _pending;
            private bool _running;

            protected override SyncingSubscription[] BuildSnapshot(HashSet<SyncingSubscription> members) => [.. members];

            protected override void Attach()
            {
                blockTree!.NewBestSuggestedBlock += OnBlock;
                blockTree.NewHeadBlock += OnBlock;
            }

            protected override void Detach()
            {
                blockTree!.NewBestSuggestedBlock -= OnBlock;
                blockTree.NewHeadBlock -= OnBlock;
            }

            private void OnBlock(object? sender, BlockEventArgs e)
            {
                lock (_lock)
                {
                    _pending = true;
                    if (_running) return;
                    _running = true;
                    ThreadPool.UnsafeQueueUserWorkItem(static hub => hub.Refresh(), this, preferLocal: false);
                }
            }

            // Query sync progress off the block-processing thread. Events received during a query request another sample.
            private void Refresh()
            {
                while (true)
                {
                    lock (_lock)
                    {
                        if (!_pending)
                        {
                            _running = false;
                            return;
                        }
                        _pending = false;
                    }

                    SyncingSubscription[] subscribers = Snapshot();
                    if (subscribers.Length == 0) continue;
                    try
                    {
                        SyncingResult result = info.GetFullInfo();
                        Status? status = null;
                        foreach (SyncingSubscription sub in subscribers)
                        {
                            if (sub._lastIsSyncing == result.IsSyncing) continue;
                            sub._lastIsSyncing = result.IsSyncing;
                            sub.ScheduleAction(sub._send, status ??= new(result));
                        }
                    }
                    catch (Exception ex)
                    {
                        ILogger logger = subscribers[0]._logger;
                        if (logger.IsError) logger.Error("Could not publish syncing status.", ex);
                    }
                }
            }
        }

        private async Task Send(Status status)
        {
            using JsonRpcResult result = CreateSubscriptionMessage(status.Result);
            await JsonRpcDuplexClient.SendJsonRpcResult(result);
        }

        public override string Type => SubscriptionType.EthSubscription.Syncing;
        public override void Dispose()
        {
            if (!_hub.Remove(this)) return;
            base.Dispose();
        }
    }
}
