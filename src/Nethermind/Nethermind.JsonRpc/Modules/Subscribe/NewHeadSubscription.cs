// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Core.Attributes;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public class NewHeadSubscription : Subscription
    {
        private readonly BroadcastHub<NewHeadSubscription, BlockReplacementEventArgs> _hub;
        private readonly bool _includeTransactions;
        private readonly NewHeadPayloadCache _payloads;
        private readonly Func<Block, Task> _send;

        [ConstructorWithSideEffect]
        public NewHeadSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IBlockTree? blockTree,
            ILogManager? logManager,
            ISpecProvider specProvider,
            IBlockForRpcFactory blockForRpcFactory,
            TransactionsOption? options = null)
            : this(jsonRpcDuplexClient, blockTree, logManager, new NewHeadPayloadCache(specProvider, blockForRpcFactory), options)
        {
        }

        [ConstructorWithSideEffect]
        internal NewHeadSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IBlockTree? blockTree,
            ILogManager? logManager,
            NewHeadPayloadCache payloads,
            TransactionsOption? options = null,
            BroadcastHub<NewHeadSubscription, BlockReplacementEventArgs>? hub = null)
            : base(jsonRpcDuplexClient, MaxQueuedBlocks)
        {
            ArgumentNullException.ThrowIfNull(blockTree);
            _hub = hub ?? CreateHub(blockTree);
            _logger = logManager?.GetClassLogger<NewHeadSubscription>() ?? throw new ArgumentNullException(nameof(logManager));
            _includeTransactions = options?.IncludeTransactions ?? false;
            _payloads = payloads;
            _send = Send;

            _hub.Add(this);
            if (_logger.IsTrace) _logger.Trace($"NewHeads subscription {Id} will track BlockAddedToMain");
        }

        internal static BroadcastHub<NewHeadSubscription, BlockReplacementEventArgs> CreateHub(IBlockTree? blockTree) => new(
            handler => blockTree!.BlockAddedToMain += handler,
            handler => blockTree!.BlockAddedToMain -= handler,
            static (subscribers, e) =>
            {
                foreach (NewHeadSubscription sub in subscribers) sub.ScheduleAction(sub._send, e.Block);
            });

        private async Task Send(Block block)
        {
            using JsonRpcResult result = CreateSubscriptionMessage(_payloads.Get(block, _includeTransactions));
            await JsonRpcDuplexClient.SendJsonRpcResult(result);
            if (_logger.IsTrace) _logger.Trace($"NewHeads subscription {Id} printed new block");
        }

        public override string Type => SubscriptionType.EthSubscription.NewHeads;

        public override void Dispose()
        {
            if (!_hub.Remove(this)) return;
            base.Dispose();
            if (_logger.IsTrace) _logger.Trace($"NewHeads subscription {Id} will no longer track BlockAddedToMain");
        }
    }
}
