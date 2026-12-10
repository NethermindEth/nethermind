// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public partial class LogsSubscription : Subscription
    {
        private readonly Hub _hub;
        private readonly Filter _predicate;
        private readonly IBlockTree _blockTree;
        private readonly LogFilter _filter;
        private readonly bool _isBlockHashFilter;
        private readonly Func<MatchedLogs, Task> _send;
        private readonly ReceiptsEventPayloadCache<Filter>.Membership _payloads;

        public LogsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IReceiptMonitor receiptCanonicalityMonitor,
            FilterStore? store,
            IBlockTree? blockTree,
            ILogManager? logManager,
            Filter? filter = null)
            : this(jsonRpcDuplexClient, receiptCanonicalityMonitor, store, blockTree, logManager, CreatePayloadCache(), filter)
        {
        }

        internal LogsSubscription(
            IJsonRpcDuplexClient jsonRpcDuplexClient,
            IReceiptMonitor receiptCanonicalityMonitor,
            FilterStore? store,
            IBlockTree? blockTree,
            ILogManager? logManager,
            ReceiptsEventPayloadCache<Filter> payloads,
            Filter? filter = null,
            Hub? hub = null)
            : base(jsonRpcDuplexClient, MaxQueuedBlocks)
        {
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            ArgumentNullException.ThrowIfNull(receiptCanonicalityMonitor);
            _hub = hub ?? new(receiptCanonicalityMonitor, NullRpcBlockFieldsProvider.Instance);
            _logger = logManager?.GetClassLogger<LogsSubscription>() ?? throw new ArgumentNullException(nameof(logManager));
            FilterStore filterStore = store ?? throw new ArgumentNullException(nameof(store));

            Hash256[]?[] topics = NormalizeTopics(filter?.Topics);
            _predicate = new Filter { Address = filter?.Address is { Count: > 0 } addresses ? [.. addresses] : null, Topics = topics };
            _filter = filterStore.CreateLogFilter(filter?.FromBlock ?? BlockParameter.Latest, filter?.ToBlock ?? BlockParameter.Latest,
                _predicate.Address, topics, setId: false);
            _isBlockHashFilter = _filter.IsBlockHashFilter;
            bool openBounds = _filter.FromBlock.Type == BlockParameterType.Latest && _filter.ToBlock.Type == BlockParameterType.Latest;
            Filter? payloadKey = openBounds
                ? _predicate.Address is null && topics.Length == 0 ? null : _predicate
                : new Filter { Address = _predicate.Address, Topics = topics, FromBlock = _filter.FromBlock, ToBlock = _filter.ToBlock };
            _payloads = payloads.Join(payloadKey);
            _send = PublishLogs;
            _hub.Add(this);
            if (_logger.IsTrace) _logger.Trace($"Logs subscription {Id} will track ReceiptsInserted.");
        }

        private static Hash256[]?[] NormalizeTopics(IEnumerable<Hash256[]?>? topics)
        {
            Hash256[]?[] slots = topics?.ToArray() ?? [];
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] is not { Length: > 0 } slot)
                {
                    slots[i] = null;
                    continue;
                }
                Hash256[] sorted = (Hash256[])slot.Clone();
                if (sorted.Length > 1)
                {
                    Array.Sort(sorted);
                    int count = 1;
                    for (int j = 1; j < sorted.Length; j++)
                        if (sorted[j] != sorted[count - 1]) sorted[count++] = sorted[j];
                    if (count != sorted.Length) Array.Resize(ref sorted, count);
                }
                slots[i] = sorted;
            }
            return slots;
        }

        /// <summary>Creates the cache the logs subscriptions of one factory share their serialized logs through.</summary>
        internal static ReceiptsEventPayloadCache<Filter> CreatePayloadCache() => new(static e =>
        {
            int logs = 0;
            foreach (TxReceipt receipt in e.TxReceipts) logs += receipt.Logs?.Length ?? 0;
            return logs;
        }, FilterComparer.Instance);

        /// <summary>Equates filters accepting the same logs of the same blocks.</summary>
        /// <remarks>Addresses are compared as a set; topics position by position, in order.</remarks>
        internal sealed class FilterComparer : IEqualityComparer<Filter>
        {
            public static readonly FilterComparer Instance = new();

            public bool Equals(Filter? x, Filter? y)
            {
                if (ReferenceEquals(x, y))
                    return true;
                if (x is null || y is null
                    || x.FromBlock != y.FromBlock
                    || x.ToBlock != y.ToBlock
                    || (x.Address is null ? y.Address is not null : y.Address is null || !x.Address.SetEquals(y.Address)))
                    return false;

                using IEnumerator<Hash256[]?> left = (x.Topics ?? []).GetEnumerator();
                using IEnumerator<Hash256[]?> right = (y.Topics ?? []).GetEnumerator();
                while (left.MoveNext())
                {
                    if (!right.MoveNext() || !TopicComparer.Instance.Equals(left.Current, right.Current))
                        return false;
                }
                return !right.MoveNext();
            }

            public int GetHashCode(Filter filter)
            {
                int addresses = 0;
                foreach (AddressAsKey address in filter.Address ?? []) addresses += address.GetHashCode();

                HashCode hash = new();
                hash.Add(filter.FromBlock);
                hash.Add(filter.ToBlock);
                hash.Add(addresses);
                foreach (Hash256[]? slot in filter.Topics ?? [])
                {
                    hash.Add(slot?.Length ?? -1);
                    foreach (Hash256 topic in slot ?? []) hash.Add(topic);
                }

                return hash.ToHashCode();
            }

            private sealed class TopicComparer : IEqualityComparer<Hash256[]?>
            {
                public static readonly TopicComparer Instance = new();

                public bool Equals(Hash256[]? x, Hash256[]? y) => x is null ? y is null : y is not null && x.AsSpan().SequenceEqual(y);

                public int GetHashCode(Hash256[]? obj) => obj?.Length ?? -1;
            }
        }

        private async Task PublishLogs(MatchedLogs matches)
        {
            ReceiptsEventArgs e = matches.Event;
            EventPayloads payloads = _payloads.ForEvent(e);
            foreach (Location location in matches.Locations ?? StreamMatches(e, matches.First))
            {
                TxReceipt receipt = e.TxReceipts[location.Receipt];
                int logIndex = e.LogIndexPerReceipt ? location.Log : location.Position;
                using JsonRpcResult result = CreateLogMessage(payloads, location.Position, e, matches.ExtraFields, logIndex, receipt, receipt.Logs![location.Log]);
                await JsonRpcDuplexClient.SendJsonRpcResult(result);
            }
        }

        private IEnumerable<Location> StreamMatches(ReceiptsEventArgs e, Location first)
        {
            int position = first.Position - first.Log;
            for (int r = first.Receipt; r < e.TxReceipts.Length; r++)
            {
                TxReceipt receipt = e.TxReceipts[r];
                if (receipt.Logs is not { Length: > 0 } logs) continue;
                if (r == first.Receipt || _filter.Matches(receipt.Bloom!))
                {
                    for (int l = r == first.Receipt ? first.Log : 0; l < logs.Length; l++)
                        if (_filter.Accepts(logs[l])) yield return new(r, l, position + l);
                }
                position += logs.Length;
            }
        }

        private JsonRpcResult CreateLogMessage(EventPayloads payloads, int position, ReceiptsEventArgs e, IDictionary<string, JsonElement>? extraFields, long logIndex, TxReceipt receipt, LogEntry log)
        {
            if (payloads.TryGet(position, out SerializedJson payload)) return CreateSubscriptionMessage(payload);

            FilterLog filterLog = new(logIndex, receipt, log, e.BlockHeader.Timestamp, e.WasRemoved, extraFields);
            return payloads.Stores ? CreateSubscriptionMessage(payloads.Store(position, filterLog)) : CreateSubscriptionMessage(filterLog);
        }

        /// <summary>
        /// Whether <paramref name="header"/> lies on the right side of <paramref name="bound"/>.
        /// </summary>
        /// <remarks>
        /// "latest"/"pending" mean an open-ended subscription, not the head at publish time: the head moves before each
        /// block's event is handled, so resolving them would drop every block below it, including a reorg's removed side.
        /// A hash is exact only in the {"blockHash": ..} form (both bounds equal); one-sided it is a position on the chain.
        /// </remarks>
        private bool IsWithinBound(BlockParameter bound, BlockHeader header, bool lowerBound) => bound.Type switch
        {
            BlockParameterType.Latest or BlockParameterType.Pending => true,
            BlockParameterType.Earliest when lowerBound => true,
            BlockParameterType.BlockNumber => IsOnSide(header.Number, bound.BlockNumber, lowerBound),
            BlockParameterType.BlockHash when _isBlockHashFilter => header.Hash == bound.BlockHash,
            _ => IsOnSide(header.Number, _blockTree.FindHeader(bound)?.Number, lowerBound),
        };

        private static bool IsOnSide(ulong number, ulong? bound, bool lowerBound) => lowerBound ? number >= bound : number <= bound;

        public override string Type => SubscriptionType.EthSubscription.Logs;
        public override void Dispose()
        {
            if (!_hub.Remove(this)) return;
            _payloads.Dispose();
            base.Dispose();
            if (_logger.IsTrace) _logger.Trace($"Logs subscription {Id} will no longer track ReceiptsInserted.");
        }
    }
}
